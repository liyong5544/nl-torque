using System.Buffers.Binary;
using System.Collections;
using System.Text.Json;

namespace Nl.Torque.Services;

/// <summary>
/// Bounded-memory waveform staging. Every segment is at most 8 MiB; only a 64 KiB
/// write buffer and a 64 KiB read cache are retained. Seal can shorten the logical
/// waveform to exclude falling-edge confirmation samples without rewriting files.
/// A failed save retains these files as the recoverable source of truth.
/// </summary>
internal sealed class SampleSpool : IReadOnlyList<double>, IDisposable
{
    private const int DefaultSamplesPerSegment = 1_048_576;
    private const int BufferBytes = 65_536;
    internal const string AngleFileName = "angles.json";
    internal const string AngleEncoding = "json-nullable-f64-v1";
    private readonly int _samplesPerSegment;
    private readonly byte[] _readCache = new byte[BufferBytes];
    private FileStream? _writer;
    private int _writeSegment;
    private int _physicalCount;
    private int _count;
    private int _cachedFirst = -1;
    private int _cachedCount;
    private bool _sealed;
    private bool _keepFiles;
    private bool _disposed;

    public string DirectoryPath { get; }
    public int Count => _count;
    public int SamplesPerSegment => _samplesPerSegment;

    public SampleSpool(string? parentDirectory = null, int samplesPerSegment = DefaultSamplesPerSegment)
    {
        if (samplesPerSegment is < 1 or > DefaultSamplesPerSegment)
            throw new ArgumentOutOfRangeException(nameof(samplesPerSegment));
        _samplesPerSegment = samplesPerSegment;
        parentDirectory ??= Path.Combine(Environment.GetEnvironmentVariable("NL_V3_DATA_DIR")
            ?? Path.Combine(AppContext.BaseDirectory,"data"), "pending-waveforms");
        DirectoryPath = Path.Combine(parentDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DirectoryPath);
        _writer = OpenWriter(0);
    }

    public void Append(double value)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_sealed) throw new InvalidOperationException("The waveform is sealed for saving.");
        if (_physicalCount == int.MaxValue)
            throw new IOException("单次测量超过可表示的采样点数；已保留现有数据，请分次测量。");
        var segment = _physicalCount / _samplesPerSegment;
        if (segment != _writeSegment)
        {
            _writer!.Dispose();
            _writer = null;
            _writer = OpenWriter(segment);
            _writeSegment = segment;
        }
        Span<byte> bytes = stackalloc byte[sizeof(double)];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, BitConverter.DoubleToInt64Bits(value));
        _writer!.Write(bytes);
        _count = ++_physicalCount;
    }

    public void Seal(int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (count < 0 || count > _physicalCount) throw new ArgumentOutOfRangeException(nameof(count));
        if (_writer is not null)
        {
            _writer.Flush(flushToDisk: true);
            _writer.Dispose();
            _writer = null;
        }
        _count = count;
        _sealed = true;
        _cachedFirst = -1;
        _cachedCount = 0; // A retry must reload sample zero instead of shifting the previous read cache.
    }

    public double this[int index]
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_sealed) throw new InvalidOperationException("Seal the waveform before reading.");
            if ((uint)index >= (uint)_count) throw new ArgumentOutOfRangeException(nameof(index));
            if (index < _cachedFirst || index >= _cachedFirst + _cachedCount)
            {
                var segment = index / _samplesPerSegment;
                var localIndex = index % _samplesPerSegment;
                var firstLocal = localIndex / (BufferBytes / sizeof(double)) * (BufferBytes / sizeof(double));
                _cachedFirst = segment * _samplesPerSegment + firstLocal;
                _cachedCount = Math.Min(BufferBytes / sizeof(double),
                    Math.Min(_samplesPerSegment - firstLocal, _count - _cachedFirst));
                using var stream = new FileStream(SegmentPath(segment), FileMode.Open,
                    FileAccess.Read, FileShare.Read, BufferBytes, FileOptions.SequentialScan);
                stream.Position = (long)firstLocal * sizeof(double);
                stream.ReadExactly(_readCache.AsSpan(0, _cachedCount * sizeof(double)));
            }
            return BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(
                _readCache.AsSpan((index - _cachedFirst) * sizeof(double), sizeof(double))));
        }
    }

    // Commit the complete angle snapshot before publishing a manifest that refers
    // to it. The temporary file is in the same directory so rename is atomic.
    public void WriteAngles(IReadOnlyList<double?> angles, int expectedCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (angles.Count != expectedCount)
            throw new InvalidDataException("角度与扭矩暂存样本数量不一致。");
        if (angles.Any(angle => angle is double value && !double.IsFinite(value)))
            throw new InvalidDataException("角度暂存包含非有限数值，无法写入恢复文件。");
        var path = Path.Combine(DirectoryPath, AngleFileName);
        var temporaryPath = path + ".tmp";
        using (var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, angles);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporaryPath, path, overwrite: true);
    }

    public void KeepFiles() => _keepFiles = true;
    public void DeleteFilesAfterSave() => _keepFiles = false;

    public IEnumerator<double> GetEnumerator()
    {
        for (var index = 0; index < Count; index++) yield return this[index];
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _writer?.Dispose(); }
        finally
        {
            _writer = null;
            if (!_keepFiles && Directory.Exists(DirectoryPath)) Directory.Delete(DirectoryPath, recursive: true);
        }
    }

    private string SegmentPath(int segment) => Path.Combine(DirectoryPath, $"samples-{segment + 1:D6}.f64le");
    private FileStream OpenWriter(int segment) => new(SegmentPath(segment), FileMode.CreateNew,
        FileAccess.Write, FileShare.Read, BufferBytes, FileOptions.SequentialScan);

    internal static bool SelfTest()
    {
        var parent = Path.Combine(Path.GetTempPath(), "nl-spool-selftest-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var spool = new SampleSpool(parent, 257);
            for (var index = 0; index < 20_011; index++) spool.Append(index * -.25);
            spool.Seal(20_003);
            if (spool.Count != 20_003 || Directory.GetFiles(spool.DirectoryPath, "*.f64le").Length < 2) return false;
            for (var index = spool.Count - 1; index >= 0; index--)
                if (spool[index] != index * -.25) return false;
            return Directory.GetFiles(spool.DirectoryPath, "*.f64le")
                .All(path => new FileInfo(path).Length <= 257L * sizeof(double)) && StressTest();
        }
        finally { if (Directory.Exists(parent)) Directory.Delete(parent, recursive: true); }
    }

    internal static bool StressTest()
    {
        // The waveform alone exceeds the generous heap budget: accidentally
        // retaining a whole double[]/List<double> should fail this regression.
        const int pointCount = 3_000_007;
        const long heapBudget = 16_000_000;
        var parent = Path.Combine(Path.GetTempPath(), "nl-spool-stress-" + Guid.NewGuid().ToString("N"));
        var heapBefore = GC.GetTotalMemory(forceFullCollection: true);
        try
        {
            using var spool = new SampleSpool(parent);
            for (var index = 0; index < pointCount; index++) spool.Append(index * -.125);
            var heapAfterWrite = GC.GetTotalMemory(forceFullCollection: true);
            spool.Seal(pointCount);
            // Verify every sample without ever building an in-memory waveform.
            for (var index = 0; index < pointCount; index++)
                if (spool[index] != index * -.125) return false;
            foreach (var index in new[]
            {
                pointCount - 1, 2 * DefaultSamplesPerSegment + 1, 2 * DefaultSamplesPerSegment,
                2 * DefaultSamplesPerSegment - 1, DefaultSamplesPerSegment + 1,
                DefaultSamplesPerSegment, DefaultSamplesPerSegment - 1, 8192, 8191, 1, 0
            })
                if (spool[index] != index * -.125) return false;
            var heapAfterRead = GC.GetTotalMemory(forceFullCollection: true);
            var heapGrowth = Math.Max(0, Math.Max(heapAfterWrite, heapAfterRead) - heapBefore);
            var files = Directory.GetFiles(spool.DirectoryPath, "*.f64le");
            var totalBytes = files.Sum(path => new FileInfo(path).Length);
            var maximumFileBytes = files.Max(path => new FileInfo(path).Length);
            Console.WriteLine($"[spool-stress] points={pointCount}; segments={files.Length}; " +
                $"file_bytes={totalBytes}; max_file_bytes={maximumFileBytes}; " +
                $"managed_heap_growth={heapGrowth}; heap_budget={heapBudget}");
            GC.KeepAlive(spool);
            return spool.Count == pointCount && files.Length >= 3 &&
                totalBytes == (long)pointCount * sizeof(double) &&
                maximumFileBytes <= (long)DefaultSamplesPerSegment * sizeof(double) && heapGrowth < heapBudget;
        }
        finally { if (Directory.Exists(parent)) Directory.Delete(parent, recursive: true); }
    }
}
