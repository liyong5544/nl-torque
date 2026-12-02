using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Nl.Torque.Models;

namespace Nl.Torque.Services;

/// <summary>
/// Single-process, bounded-file history storage. A record is published only after all of
/// its waveform chunks are durable. Fixed-width states let publication/deletion succeed
/// without growing an otherwise full owner database. Tombstones retain the ID high-water
/// mark, and interrupted writes/deletes are cleaned on the next Initialize.
/// </summary>
public sealed class HistoryShardStore
{
    public const long DefaultMaxFileBytes = 96_000_000;
    public const long AbsoluteMaxFileBytes = 100_000_000;
    private const int PageSize = 4096;
    private const int MinimumFileBytes = 65_536;
    private static readonly ConcurrentDictionary<string, DirectoryState> DirectoryStates =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly string _directory;
    private readonly long _maxFileBytes;
    private readonly int _samplesPerChunk;
    private readonly DirectoryState _state;
    private bool _initialized;

    private sealed class DirectoryState
    {
        public object Gate { get; } = new();
        public long HighestId;
    }

    private sealed record Shard(int Number, string Path);
    private sealed record Owner(string Path, string State, int SampleCount, int ChunkCount);
    private sealed record Receipt(string Path, long RecordId, bool Committed);

    public HistoryShardStore(string directory, long maxFileBytes = DefaultMaxFileBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (maxFileBytes < MinimumFileBytes || maxFileBytes > AbsoluteMaxFileBytes)
            throw new ArgumentOutOfRangeException(nameof(maxFileBytes),
                $"History file limit must be between {MinimumFileBytes} and {AbsoluteMaxFileBytes} bytes.");
        _directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        _maxFileBytes = maxFileBytes;
        // Leave ample room for schema, metadata and B-tree/overflow-page overhead.
        _samplesPerChunk = (int)Math.Min(262_144L, (maxFileBytes - 32_768) / 4) / sizeof(double);
        _state = DirectoryStates.GetOrAdd(_directory, _ => new DirectoryState());
    }

    public void Initialize()
    {
        lock (_state.Gate) InitializeCore();
    }

    public long Add(TestRecord record, IReadOnlyList<double> samples)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(samples);
        lock (_state.Gate)
        {
            EnsureInitialized();
            var id = checked(_state.HighestId + 1);
            _state.HighestId = id;
            return WriteRecord(record, samples, id);
        }
    }

    /// <summary>Durable idempotency by event identity, never by sample value or timestamp.</summary>
    public long AddOnce(TestRecord record, IReadOnlyList<double> samples, string receiptKey)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentException.ThrowIfNullOrWhiteSpace(receiptKey);
        if (receiptKey.Length > 128) throw new ArgumentOutOfRangeException(nameof(receiptKey));
        lock (_state.Gate)
        {
            EnsureInitialized();
            var receipt = FindReceipt(receiptKey);
            if (receipt is { Committed: true })
            {
                // A committed receipt survives user deletion: replay must not revive it.
                record.Id = receipt.RecordId;
                record.SampleCount = samples.Count;
                return receipt.RecordId;
            }
            if (receipt is not null)
            {
                var owner = FindOwner(receipt.RecordId);
                if (owner?.State == "C") throw new InvalidDataException("Uncommitted receipt references a published history record.");
                if (owner is not null) SetState(owner.Path, receipt.RecordId, "D");
                CleanupChunks(receipt.RecordId);
                if (owner is not null) SetState(owner.Path, receipt.RecordId, "X");
                using var connection = Open(receipt.Path);
                using var command = connection.CreateCommand();
                command.CommandText = "DELETE FROM history_receipts WHERE receipt_key=$key AND committed=0";
                command.Parameters.AddWithValue("$key", receiptKey);
                command.ExecuteNonQuery();
            }
            var id = checked(_state.HighestId + 1);
            _state.HighestId = id;
            return WriteRecord(record, samples, id, receiptKey);
        }
    }

    /// <summary>Preserves record.Id. IDs already present, including tombstones, are rejected.</summary>
    public long Import(TestRecord record, IReadOnlyList<double> samples)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(samples);
        if (record.Id <= 0) throw new ArgumentOutOfRangeException(nameof(record), "Import requires a positive ID.");
        lock (_state.Gate)
        {
            EnsureInitialized();
            if (FindOwner(record.Id) is not null)
                throw new InvalidOperationException($"History ID {record.Id} already exists or was deleted.");
            _state.HighestId = Math.Max(_state.HighestId, record.Id);
            return WriteRecord(record, samples, record.Id);
        }
    }

    public bool Contains(long id)
    {
        lock (_state.Gate)
        {
            EnsureInitialized();
            return FindOwner(id)?.State == "C";
        }
    }

    /// <summary>Persist the legacy AUTOINCREMENT watermark, including IDs already deleted there.</summary>
    public void ReserveIdHighWatermark(long highWatermark)
    {
        if (highWatermark < 0) throw new ArgumentOutOfRangeException(nameof(highWatermark));
        if (highWatermark == 0) return;
        lock (_state.Gate)
        {
            EnsureInitialized();
            _state.HighestId = Math.Max(_state.HighestId, highWatermark);
            if (FindOwner(highWatermark) is not null) return;
            var path = Append(connection => InsertRecord(connection, new TestRecord(), highWatermark, 0, 0));
            SetState(path, highWatermark, "X");
        }
    }

    public List<TestRecord> LoadHistory(long? toolId = null, string? search = null) =>
        Query(toolId, search, 0, int.MaxValue);

    /// <summary>Stable ordering by UTC start time, then global ID, both descending.</summary>
    public List<TestRecord> Query(long? toolId = null, string? search = null, int offset = 0, int limit = 100,
        string? result = null, DateTimeOffset? startedFrom = null, DateTimeOffset? startedBefore = null, IReadOnlyList<long>? toolIds = null, IReadOnlyList<long>? recordIds = null, string? category = null)
    {
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (limit < 0) throw new ArgumentOutOfRangeException(nameof(limit));
        lock (_state.Gate)
        {
            EnsureInitialized();
            if (limit == 0) return new List<TestRecord>();
            // Each shard returns at most offset+limit metadata rows; no waveform BLOB is
            // selected. Keep only the global best rows, not every shard's full result.
            var needed = (long)offset + limit;
            var newest = new SortedSet<TestRecord>(RecordComparer.Instance);
            foreach (var shard in ListShards())
            {
                using var connection = Open(shard.Path);
                using var command = connection.CreateCommand();
                command.CommandText = $"""
                    SELECT id, tool_id, tool_name, serial_number, started_at, ended_at,
                           test_mode, channel, sample_period_us, sample_rate_hz,
                           dropped_samples, result_value, sample_count, cm, cmk, result,
                           {PulseSnapshotProjection(connection)},
                           {MeasurementSnapshotProjection(connection)},
                           {TestOriginProjection(connection)},
                           {JudgementContextProjection(connection)}
                    FROM history_records
                    {HistoryFilterSql(connection)}
                    ORDER BY started_ticks DESC, id DESC LIMIT $limit
                    """;
                AddFilter(command, toolId, search, result, startedFrom, startedBefore, toolIds, recordIds, category);
                command.Parameters.AddWithValue("$limit", needed);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    newest.Add(ReadRecord(reader));
                    if (newest.Count > needed) newest.Remove(newest.Max!);
                }
            }
            return newest.Skip(offset).Take(limit).ToList();
        }
    }

    public long Count(long? toolId = null, string? search = null, string? result = null,
        DateTimeOffset? startedFrom = null, DateTimeOffset? startedBefore = null, IReadOnlyList<long>? toolIds = null, string? category = null)
    {
        lock (_state.Gate)
        {
            EnsureInitialized();
            long count = 0;
            foreach (var shard in ListShards())
            {
                using var connection = Open(shard.Path);
                using var command = connection.CreateCommand();
                command.CommandText = $"SELECT COUNT(*) FROM history_records {HistoryFilterSql(connection)}";
                AddFilter(command, toolId, search, result, startedFrom, startedBefore, toolIds, null, category);
                count = checked(count + Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture));
            }
            return count;
        }
    }

    public List<DateTime> ListRecordDates()
    {
        lock (_state.Gate)
        {
            EnsureInitialized();
            var dates = new HashSet<DateTime>();
            foreach (var shard in ListShards())
            {
                using var connection = Open(shard.Path);
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT DISTINCT substr(started_at,1,10) FROM history_records WHERE record_state='C'";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                    if (DateTime.TryParseExact(reader.GetString(0), "yyyy-MM-dd",
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                        dates.Add(date.Date);
            }
            return dates.OrderByDescending(date => date).ToList();
        }
    }

    public double[]? LoadSamples(long id)
    {
        lock (_state.Gate)
        {
            EnsureInitialized();
            var owner = FindOwner(id);
            if (owner is null || owner.State != "C") return null;
            var result = new double[owner.SampleCount];
            var expectedSequence = 0;
            var expectedOffset = 0;
            // Appends always proceed from lower to higher shard numbers, so this is also
            // chunk order. Only one bounded chunk BLOB is materialized at a time.
            foreach (var shard in ListShards())
            {
                using var connection = Open(shard.Path);
                using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT sequence, sample_offset, sample_count, samples
                    FROM sample_chunks WHERE record_id=$id ORDER BY sequence
                    """;
                command.Parameters.AddWithValue("$id", id);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var sequence = reader.GetInt32(0);
                    var sampleOffset = reader.GetInt32(1);
                    var sampleCount = reader.GetInt32(2);
                    var bytes = (byte[])reader[3];
                    if (sequence != expectedSequence || sampleOffset != expectedOffset || sampleCount <= 0 ||
                        bytes.LongLength != (long)sampleCount * sizeof(double) ||
                        (long)sampleOffset + sampleCount > result.Length)
                        throw new InvalidDataException($"测试记录 {id} 的波形分块损坏或缺失。");
                    for (var i = 0; i < sampleCount; i++)
                        result[sampleOffset + i] = BitConverter.Int64BitsToDouble(
                            BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(i * sizeof(double), sizeof(double))));
                    expectedOffset += sampleCount;
                    expectedSequence++;
                }
            }
            if (expectedOffset != result.Length || expectedSequence != owner.ChunkCount)
                throw new InvalidDataException($"测试记录 {id} 的波形分块不完整。");
            return result;
        }
    }

    /// <summary>
    /// Each record is atomically hidden before any of its chunks are removed. A batch is
    /// deliberately per-record atomic, not a distributed transaction across owner files.
    /// </summary>
    public int Delete(IEnumerable<long> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        lock (_state.Gate)
        {
            EnsureInitialized();
            var deleted = 0;
            try
            {
                foreach (var id in ids.Distinct().ToArray())
                {
                    var owner = FindOwner(id);
                    if (owner is null || owner.State == "X") continue;
                    SetState(owner.Path, id, "D");
                    if (owner.State == "C") deleted++;
                    CleanupChunks(id);
                    SetState(owner.Path, id, "X");
                }
            }
            catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
            {
                throw new HistoryDeleteException(deleted, error);
            }
            return deleted;
        }
    }

    /// <summary>Reclaims pages released by permanent record and waveform deletion.</summary>
    public void Compact()
    {
        lock (_state.Gate)
        {
            EnsureInitialized();
            foreach (var shard in ListShards())
            {
                using var connection = Open(shard.Path);
                using var command = connection.CreateCommand();
                command.CommandText = "VACUUM";
                command.ExecuteNonQuery();
            }
        }
    }

    private long WriteRecord(TestRecord record, IReadOnlyList<double> samples, long id, string? receiptKey = null)
    {
        var sampleCount = samples.Count;
        var chunkCount = (int)(((long)sampleCount + _samplesPerChunk - 1) / _samplesPerChunk);
        string? ownerPath = null;
        try
        {
            ownerPath = Append(connection =>
            {
                if (receiptKey is null) { InsertRecord(connection, record, id, sampleCount, chunkCount); return; }
                EnsureReceiptSchema(connection);
                using var transaction = connection.BeginTransaction();
                InsertRecord(connection, record, id, sampleCount, chunkCount, transaction);
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO history_receipts(receipt_key,record_id,committed) VALUES($key,$id,0)";
                command.Parameters.AddWithValue("$key", receiptKey);
                command.Parameters.AddWithValue("$id", id);
                command.ExecuteNonQuery();
                transaction.Commit();
            });
            for (var sequence = 0; sequence < chunkCount; sequence++)
            {
                var sampleOffset = checked(sequence * _samplesPerChunk);
                var count = Math.Min(_samplesPerChunk, sampleCount - sampleOffset);
                var bytes = new byte[count * sizeof(double)];
                for (var i = 0; i < count; i++)
                    BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(i * sizeof(double), sizeof(double)),
                        BitConverter.DoubleToInt64Bits(samples[sampleOffset + i]));
                Append(connection =>
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = """
                        INSERT INTO sample_chunks(record_id, sequence, sample_offset, sample_count, samples)
                        VALUES($id, $sequence, $offset, $count, $samples)
                        """;
                    command.Parameters.AddWithValue("$id", id);
                    command.Parameters.AddWithValue("$sequence", sequence);
                    command.Parameters.AddWithValue("$offset", sampleOffset);
                    command.Parameters.AddWithValue("$count", count);
                    command.Parameters.Add("$samples", SqliteType.Blob).Value = bytes;
                    command.ExecuteNonQuery();
                });
            }
            PublishRecord(ownerPath, id, receiptKey);
            record.Id = id;
            record.SampleCount = sampleCount;
            return id;
        }
        catch
        {
            if (receiptKey is not null)
            {
                // An ambiguous I/O failure at COMMIT must never undo a receipt
                // which was actually published. If this read also fails, leave
                // the entire attempt intact for startup/retry reconciliation.
                var receipt = FindReceipt(receiptKey);
                if (receipt is { Committed: true })
                {
                    record.Id = receipt.RecordId;
                    record.SampleCount = sampleCount;
                    return receipt.RecordId;
                }
            }
            if (ownerPath is not null)
            {
                // Failure to clean (e.g. disk unplugged) leaves a non-visible P/D row.
                // Its ID remains reserved and Initialize will retry cleanup after recovery.
                try
                {
                    SetState(ownerPath, id, "D");
                    CleanupChunks(id);
                    SetState(ownerPath, id, "X");
                }
                catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    private void EnsureInitialized()
    {
        if (!_initialized) InitializeCore();
    }

    private void InitializeCore()
    {
        Directory.CreateDirectory(_directory);
        var shards = ListShards();
        if (shards.Count == 0) shards.Add(CreateShard(1));
        var incomplete = new List<(string Path, long Id)>();
        foreach (var shard in shards)
        {
            using var connection = Open(shard.Path);
            EnsureSchema(connection);
            // A legacy shard may already be physically full. It stays readable;
            // receipt writes roll into a new shard rather than raising its cap.
            try { EnsureReceiptSchema(connection); }
            catch (SqliteException error) when (error.SqliteErrorCode == 13) { }
            // Nullable additions never rewrite historical rows. Full legacy shards
            // may retain their old schema; queries project NULL and writes roll.
            try { EnsurePulseSnapshotSchema(connection); }
            catch (SqliteException error) when (error.SqliteErrorCode == 13) { }
            try { EnsureMeasurementSnapshotSchema(connection); }
            catch (SqliteException error) when (error.SqliteErrorCode == 13) { }
            try { EnsureTestOriginSchema(connection); }
            catch (SqliteException error) when (error.SqliteErrorCode == 13) { }
            try { EnsureJudgementContextSchema(connection); }
            catch (SqliteException error) when (error.SqliteErrorCode == 13) { }
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COALESCE(MAX(id),0) FROM history_records";
            _state.HighestId = Math.Max(_state.HighestId,
                Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture));
            command.CommandText = "SELECT id FROM history_records WHERE record_state IN ('P','D')";
            using var reader = command.ExecuteReader();
            while (reader.Read()) incomplete.Add((shard.Path, reader.GetInt64(0)));
        }
        foreach (var (path, id) in incomplete)
        {
            SetState(path, id, "D");
            CleanupChunks(id);
            SetState(path, id, "X");
        }
        _initialized = true;
    }

    private string Append(Action<SqliteConnection> write)
    {
        var shard = ListShards().Last();
        // A failed statement is atomic. SQLITE_FULL must be retried in a NEW file;
        // arbitrary I/O, schema or constraint errors must never cause endless rolling.
        try
        {
            using var connection = Open(shard.Path);
            write(connection);
            return shard.Path;
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 13)
        {
            shard = CreateShard(checked(shard.Number + 1));
            using var connection = Open(shard.Path);
            write(connection); // If even an empty shard cannot fit, propagate once.
            return shard.Path;
        }
    }

    private Shard CreateShard(int number)
    {
        var path = Path.Combine(_directory, $"history-{number:D6}.db");
        if (File.Exists(path)) throw new IOException($"History shard already exists: {path}");
        using var connection = Open(path);
        EnsureSchema(connection);
        EnsureReceiptSchema(connection);
        return new Shard(number, path);
    }

    private List<Shard> ListShards() => Directory.Exists(_directory)
        ? Directory.EnumerateFiles(_directory, "history-*.db")
            .Select(path => (Path: path, Name: Path.GetFileNameWithoutExtension(path)))
            .Where(file => int.TryParse(file.Name.AsSpan("history-".Length), NumberStyles.None,
                CultureInfo.InvariantCulture, out var number) && number > 0)
            .Select(file => new Shard(int.Parse(file.Name.AsSpan("history-".Length), CultureInfo.InvariantCulture), file.Path))
            .OrderBy(file => file.Number).ToList()
        : new List<Shard>();

    private SqliteConnection Open(string path)
    {
        if (File.Exists(path) && new FileInfo(path).Length > _maxFileBytes)
            throw new InvalidDataException($"History shard exceeds configured file limit: {path}");
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 30
        }.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"""
                PRAGMA page_size={PageSize}; PRAGMA journal_mode=DELETE;
                PRAGMA synchronous=FULL; PRAGMA cache_spill=OFF;
                """;
            command.ExecuteNonQuery();
            command.CommandText = "PRAGMA page_size";
            var pageSize = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            // With cache_spill disabled each transaction uses one rollback journal
            // header and at most one original image per database page. The 1/16 reserve
            // covers page-number/checksum overhead plus the sector-aligned header, so
            // the ACTIVE journal, as well as the database, stays below the file cap.
            var maxPages = (_maxFileBytes * 15 / 16) / pageSize;
            command.CommandText = $"PRAGMA max_page_count={maxPages}";
            if (Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) > maxPages)
                throw new InvalidDataException($"History shard cannot satisfy configured file limit: {path}");
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static void EnsureSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS history_records (
                id INTEGER PRIMARY KEY,
                record_state TEXT NOT NULL CHECK(record_state IN ('P','C','D','X')),
                tool_id INTEGER NOT NULL,
                tool_name TEXT NOT NULL,
                serial_number TEXT NOT NULL,
                started_at TEXT NOT NULL,
                ended_at TEXT NOT NULL,
                started_ticks INTEGER NOT NULL,
                test_mode TEXT NOT NULL,
                channel INTEGER NOT NULL,
                sample_period_us INTEGER NOT NULL,
                sample_rate_hz REAL NOT NULL,
                dropped_samples INTEGER NOT NULL,
                result_value REAL NOT NULL,
                sample_count INTEGER NOT NULL,
                chunk_count INTEGER NOT NULL,
                cm REAL,
                cmk REAL,
                result TEXT NOT NULL,
                pulse_lower_limit REAL,
                pulse_upper_limit REAL,
                torque_target REAL,
                torque_lower_limit REAL,
                torque_upper_limit REAL,
                angle_target_deg REAL,
                angle_tolerance_percent REAL,
                test_origin TEXT,
                judgement_uses_kgf_centimetres INTEGER,
                measured_angle_degrees REAL
            );
            CREATE INDEX IF NOT EXISTS ix_history_started ON history_records(started_ticks DESC, id DESC);
            CREATE INDEX IF NOT EXISTS ix_history_tool ON history_records(tool_id, started_ticks DESC, id DESC);
            CREATE TABLE IF NOT EXISTS sample_chunks (
                record_id INTEGER NOT NULL,
                sequence INTEGER NOT NULL,
                sample_offset INTEGER NOT NULL,
                sample_count INTEGER NOT NULL,
                samples BLOB NOT NULL,
                PRIMARY KEY(record_id, sequence)
            );
            PRAGMA user_version=1;
            """;
        command.ExecuteNonQuery();
    }

    private static void EnsureReceiptSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS history_receipts (
                receipt_key TEXT PRIMARY KEY,
                record_id INTEGER NOT NULL,
                committed INTEGER NOT NULL CHECK(committed IN (0,1))
            ) WITHOUT ROWID;
            """;
        command.ExecuteNonQuery();
    }

    private static (bool Lower, bool Upper) PulseSnapshotColumns(SqliteConnection connection,
        SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA table_info(history_records)";
        using var reader = command.ExecuteReader();
        bool lower = false, upper = false;
        while (reader.Read())
        {
            lower |= reader.GetString(1) == "pulse_lower_limit";
            upper |= reader.GetString(1) == "pulse_upper_limit";
        }
        return (lower, upper);
    }

    private static string PulseSnapshotProjection(SqliteConnection connection)
    {
        var columns = PulseSnapshotColumns(connection);
        return (columns.Lower ? "pulse_lower_limit" : "NULL AS pulse_lower_limit") + ", " +
            (columns.Upper ? "pulse_upper_limit" : "NULL AS pulse_upper_limit");
    }

    private static void EnsurePulseSnapshotSchema(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        var columns = PulseSnapshotColumns(connection, transaction);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        if (!columns.Lower)
        {
            command.CommandText = "ALTER TABLE history_records ADD COLUMN pulse_lower_limit REAL";
            command.ExecuteNonQuery();
        }
        if (!columns.Upper)
        {
            command.CommandText = "ALTER TABLE history_records ADD COLUMN pulse_upper_limit REAL";
            command.ExecuteNonQuery();
        }
    }

    private static readonly string[] MeasurementSnapshotColumnNames =
        ["torque_target", "torque_lower_limit", "torque_upper_limit", "angle_target_deg", "angle_tolerance_percent"];

    private static HashSet<string> MeasurementSnapshotColumns(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA table_info(history_records)";
        using var reader = command.ExecuteReader();
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) columns.Add(reader.GetString(1));
        return columns;
    }

    private static string MeasurementSnapshotProjection(SqliteConnection connection)
    {
        var columns = MeasurementSnapshotColumns(connection);
        return string.Join(", ", MeasurementSnapshotColumnNames.Select(name => columns.Contains(name) ? name : $"NULL AS {name}"));
    }

    private static void EnsureMeasurementSnapshotSchema(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        var columns = MeasurementSnapshotColumns(connection, transaction);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        foreach (var name in MeasurementSnapshotColumnNames)
        {
            if (columns.Contains(name)) continue;
            command.CommandText = $"ALTER TABLE history_records ADD COLUMN {name} REAL";
            command.ExecuteNonQuery();
        }
    }

    private static bool HasTestOriginColumn(SqliteConnection connection,
        SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA table_info(history_records)";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            if (reader.GetString(1) == "test_origin") return true;
        return false;
    }

    private static string TestOriginProjection(SqliteConnection connection) =>
        HasTestOriginColumn(connection) ? "test_origin" : "NULL AS test_origin";

    private static void EnsureTestOriginSchema(SqliteConnection connection,
        SqliteTransaction? transaction = null)
    {
        if (HasTestOriginColumn(connection, transaction)) return;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "ALTER TABLE history_records ADD COLUMN test_origin TEXT";
        command.ExecuteNonQuery();
    }

    private static readonly (string Name, string Type)[] JudgementContextColumns =
        [("judgement_uses_kgf_centimetres", "INTEGER"), ("measured_angle_degrees", "REAL")];

    private static string JudgementContextProjection(SqliteConnection connection)
    {
        var columns = MeasurementSnapshotColumns(connection);
        return string.Join(", ", JudgementContextColumns.Select(column =>
            columns.Contains(column.Name) ? column.Name : $"NULL AS {column.Name}"));
    }

    private static void EnsureJudgementContextSchema(SqliteConnection connection,
        SqliteTransaction? transaction = null)
    {
        var columns = MeasurementSnapshotColumns(connection, transaction);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        foreach (var (name, type) in JudgementContextColumns)
        {
            if (columns.Contains(name)) continue;
            command.CommandText = $"ALTER TABLE history_records ADD COLUMN {name} {type}";
            command.ExecuteNonQuery();
        }
    }

    private Receipt? FindReceipt(string receiptKey)
    {
        foreach (var shard in ListShards())
        {
            using var connection = Open(shard.Path);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='history_receipts'";
            if (command.ExecuteScalar() is null) continue;
            command.CommandText = "SELECT record_id,committed FROM history_receipts WHERE receipt_key=$key";
            command.Parameters.AddWithValue("$key", receiptKey);
            using var reader = command.ExecuteReader();
            if (reader.Read()) return new Receipt(shard.Path, reader.GetInt64(0), reader.GetInt64(1) == 1);
        }
        return null;
    }

    private void PublishRecord(string path, long id, string? receiptKey)
    {
        if (receiptKey is null) { SetState(path, id, "C"); return; }
        using var connection = Open(path);
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE history_records SET record_state='C' WHERE id=$id";
        command.Parameters.AddWithValue("$id", id);
        if (command.ExecuteNonQuery() != 1) throw new InvalidDataException("History record owner is missing.");
        command.CommandText = "UPDATE history_receipts SET committed=1 WHERE receipt_key=$key AND record_id=$id";
        command.Parameters.AddWithValue("$key", receiptKey);
        if (command.ExecuteNonQuery() != 1) throw new InvalidDataException("History receipt is missing.");
        transaction.Commit();
    }

    private static void InsertRecord(SqliteConnection connection, TestRecord record, long id, int sampleCount, int chunkCount,
        SqliteTransaction? transaction = null)
    {
        EnsurePulseSnapshotSchema(connection, transaction);
        EnsureMeasurementSnapshotSchema(connection, transaction);
        EnsureTestOriginSchema(connection, transaction);
        EnsureJudgementContextSchema(connection, transaction);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO history_records
              (id, record_state, tool_id, tool_name, serial_number, started_at, ended_at,
               started_ticks, test_mode, channel, sample_period_us, sample_rate_hz,
               dropped_samples, result_value, sample_count, chunk_count, cm, cmk, result,
               pulse_lower_limit, pulse_upper_limit, torque_target, torque_lower_limit,
               torque_upper_limit, angle_target_deg, angle_tolerance_percent, test_origin,
               judgement_uses_kgf_centimetres, measured_angle_degrees)
            VALUES
              ($id, 'P', $toolId, $toolName, $serial, $startedAt, $endedAt, $ticks,
               $mode, $channel, $period, $rate, $dropped, $value, $count, $chunks, $cm, $cmk, $result,
               $pulseLower, $pulseUpper, $torqueTarget, $torqueLower, $torqueUpper, $angleTarget, $angleTolerance, $testOrigin,
               $judgementUsesKgfCentimetres, $measuredAngleDegrees)
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$toolId", record.ToolId);
        command.Parameters.AddWithValue("$toolName", record.ToolName);
        command.Parameters.AddWithValue("$serial", record.SerialNumber);
        command.Parameters.AddWithValue("$startedAt", record.StartedAt.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$endedAt", record.EndedAt.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$ticks", record.StartedAt.UtcDateTime.Ticks);
        command.Parameters.AddWithValue("$mode", record.TestMode);
        command.Parameters.AddWithValue("$channel", record.Channel);
        command.Parameters.AddWithValue("$period", record.SamplePeriodMicroseconds);
        command.Parameters.AddWithValue("$rate", record.SampleRateHz);
        command.Parameters.AddWithValue("$dropped", record.DroppedSamples);
        command.Parameters.AddWithValue("$value", record.ResultValue);
        command.Parameters.AddWithValue("$count", sampleCount);
        command.Parameters.AddWithValue("$chunks", chunkCount);
        command.Parameters.AddWithValue("$cm", (object?)record.Cm ?? DBNull.Value);
        command.Parameters.AddWithValue("$cmk", (object?)record.Cmk ?? DBNull.Value);
        command.Parameters.AddWithValue("$result", record.Result);
        command.Parameters.AddWithValue("$pulseLower", (object?)record.PulseLowerLimit ?? DBNull.Value);
        command.Parameters.AddWithValue("$pulseUpper", (object?)record.PulseUpperLimit ?? DBNull.Value);
        command.Parameters.AddWithValue("$torqueTarget", (object?)record.TorqueTarget ?? DBNull.Value);
        command.Parameters.AddWithValue("$torqueLower", (object?)record.TorqueLowerLimit ?? DBNull.Value);
        command.Parameters.AddWithValue("$torqueUpper", (object?)record.TorqueUpperLimit ?? DBNull.Value);
        command.Parameters.AddWithValue("$angleTarget", (object?)record.AngleTargetDegrees ?? DBNull.Value);
        command.Parameters.AddWithValue("$angleTolerance", (object?)record.AngleTolerancePercent ?? DBNull.Value);
        command.Parameters.AddWithValue("$testOrigin", (object?)record.TestOrigin ?? DBNull.Value);
        command.Parameters.AddWithValue("$judgementUsesKgfCentimetres",
            record.JudgementUsesKgfCentimetres is bool usesKgfCentimetres ? (object)(usesKgfCentimetres ? 1 : 0) : DBNull.Value);
        command.Parameters.AddWithValue("$measuredAngleDegrees", (object?)record.MeasuredAngleDegrees ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private Owner? FindOwner(long id)
    {
        foreach (var shard in ListShards())
        {
            using var connection = Open(shard.Path);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT record_state, sample_count, chunk_count FROM history_records WHERE id=$id";
            command.Parameters.AddWithValue("$id", id);
            using var reader = command.ExecuteReader();
            if (reader.Read()) return new Owner(shard.Path, reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2));
        }
        return null;
    }

    private void SetState(string path, long id, string state)
    {
        using var connection = Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE history_records SET record_state=$state WHERE id=$id";
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$id", id);
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidDataException($"History record {id} has no unique owner.");
    }

    private void CleanupChunks(long id)
    {
        foreach (var shard in ListShards())
        {
            using var connection = Open(shard.Path);
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM sample_chunks WHERE record_id=$id";
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }
    }

    private static string HistoryFilterSql(SqliteConnection connection) =>
        FilterSql.Replace("{legacyKind}", HasTestOriginColumn(connection)
            ? "(test_mode = '油压脉冲' OR COALESCE(test_origin, '') = 'pulse')"
            : "test_mode = '油压脉冲'");

    private const string FilterSql = """
        WHERE record_state='C' AND ($toolId IS NULL OR tool_id=$toolId)
          AND ($toolIds IS NULL OR tool_id IN (SELECT value FROM json_each($toolIds)))
          AND ($recordIds IS NULL OR id IN (SELECT value FROM json_each($recordIds)))
          AND ($search='' OR tool_name LIKE $pattern ESCAPE '\' OR serial_number LIKE $pattern ESCAPE '\')
          AND ($result='' OR (CASE WHEN test_mode='油压脉冲' THEN CASE WHEN pulse_lower_limit IS NULL OR pulse_upper_limit IS NULL OR pulse_lower_limit < 0 OR pulse_upper_limit <= pulse_lower_limit THEN '未设限' WHEN result_value >= pulse_lower_limit AND result_value <= pulse_upper_limit THEN '合格' ELSE '不合格' END ELSE result END)=$result)
          AND ($category = '' OR ($category = 'pulse' AND ({legacyKind})) OR ($category = 'torque' AND NOT ({legacyKind})))
          AND ($startedFrom IS NULL OR started_ticks >= $startedFrom)
          AND ($startedBefore IS NULL OR started_ticks < $startedBefore)
        """;

    private static void AddFilter(SqliteCommand command, long? toolId, string? search,
        string? result, DateTimeOffset? startedFrom, DateTimeOffset? startedBefore, IReadOnlyList<long>? toolIds, IReadOnlyList<long>? recordIds, string? category)
    {
        command.Parameters.AddWithValue("$category", category ?? "");
        search = search?.Trim() ?? "";
        command.Parameters.AddWithValue("$toolId", (object?)toolId ?? DBNull.Value);
        command.Parameters.AddWithValue("$toolIds", toolIds is null ? DBNull.Value : System.Text.Json.JsonSerializer.Serialize(toolIds));
        command.Parameters.AddWithValue("$recordIds", recordIds is null ? DBNull.Value : System.Text.Json.JsonSerializer.Serialize(recordIds));
        command.Parameters.AddWithValue("$search", search);
        // Treat typed '%'/'_' literally rather than turning them into SQL wildcards.
        command.Parameters.AddWithValue("$pattern", "%" + search.Replace("\\", "\\\\")
            .Replace("%", "\\%").Replace("_", "\\_") + "%");
        command.Parameters.AddWithValue("$result", result?.Trim() ?? "");
        command.Parameters.AddWithValue("$startedFrom", (object?)startedFrom?.UtcDateTime.Ticks ?? DBNull.Value);
        command.Parameters.AddWithValue("$startedBefore", (object?)startedBefore?.UtcDateTime.Ticks ?? DBNull.Value);
    }

    private static TestRecord ReadRecord(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0), ToolId = reader.GetInt64(1),
        ToolName = reader.GetString(2), SerialNumber = reader.GetString(3),
        StartedAt = DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture),
        EndedAt = DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture),
        TestMode = reader.GetString(6), Channel = reader.GetInt32(7),
        SamplePeriodMicroseconds = reader.GetInt64(8), SampleRateHz = reader.GetDouble(9),
        DroppedSamples = reader.GetInt64(10), ResultValue = reader.GetDouble(11),
        SampleCount = reader.GetInt32(12), Cm = reader.IsDBNull(13) ? null : reader.GetDouble(13),
        Cmk = reader.IsDBNull(14) ? null : reader.GetDouble(14), Result = reader.GetString(15),
        PulseLowerLimit = reader.IsDBNull(16) ? null : reader.GetDouble(16),
        PulseUpperLimit = reader.IsDBNull(17) ? null : reader.GetDouble(17),
        TorqueTarget = reader.IsDBNull(18) ? null : reader.GetDouble(18),
        TorqueLowerLimit = reader.IsDBNull(19) ? null : reader.GetDouble(19),
        TorqueUpperLimit = reader.IsDBNull(20) ? null : reader.GetDouble(20),
        AngleTargetDegrees = reader.IsDBNull(21) ? null : reader.GetDouble(21),
        AngleTolerancePercent = reader.IsDBNull(22) ? null : reader.GetDouble(22),
        TestOrigin = reader.IsDBNull(23) ? null : reader.GetString(23),
        JudgementUsesKgfCentimetres = reader.IsDBNull(24) ? null : reader.GetBoolean(24),
        MeasuredAngleDegrees = reader.IsDBNull(25) ? null : reader.GetDouble(25)
    };

    private sealed class RecordComparer : IComparer<TestRecord>
    {
        public static readonly RecordComparer Instance = new();
        public int Compare(TestRecord? first, TestRecord? second)
        {
            if (ReferenceEquals(first, second)) return 0;
            if (first is null) return 1;
            if (second is null) return -1;
            var time = second.StartedAt.UtcDateTime.Ticks.CompareTo(first.StartedAt.UtcDateTime.Ticks);
            return time != 0 ? time : second.Id.CompareTo(first.Id);
        }
    }
}

public sealed class HistoryDeleteException : IOException
{
    public int DeletedCount { get; }

    public HistoryDeleteException(int deletedCount, Exception innerException)
        : base($"已删除 {deletedCount} 条记录；其余删除或波形清理未完成，请刷新后重试。", innerException)
    {
        DeletedCount = deletedCount;
    }
}
