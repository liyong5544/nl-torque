using Nl.Torque.Sensors;

// Captures raw card values only; does not write hardware or mark a sensor calibrated.
public sealed class CalibrationCapture : IDisposable
{
    private const double MaximumStandardDeviationNm = 0.5;
    private const string InvalidSamples = "采集过程中通道失联、数据无效或未收到样本，请重新采集。";
    private const string UnstableSamples = "采集失败：数据不稳定，请保持稳定后重新测试。";
    private readonly object gate = new();
    private readonly ISensorHardware? hardware;
    private readonly Func<int, bool> ready;
    private readonly Func<string?>? authorizationError;
    private readonly TimeProvider clock;
    private long nextId;
    private Capture? active;
    private readonly Dictionary<int, long> zeroCaptures = new();
    private readonly Dictionary<long, Capture> jobs = new();
    public sealed record Reading(long Id, int Channel, bool Zero, double Raw, DateTimeOffset CapturedAt);
    private sealed record CaptureQuality(double? Mean, double? StandardDeviation, int RemovedCount);
    private sealed class Capture
    {
        public long Id; public int Channel; public int Seconds; public long Count;
        public List<double>? Samples = new();
        public CaptureQuality? Quality;
        public bool Invalid; public string State = "running"; public string? Error;
        public ulong LastTimestamp, Dropped; public bool HasDropped;
        public long LastArrival; public DateTimeOffset CapturedAt;
    }
    public CalibrationCapture(ISensorHardware? hardware, Func<int, bool> ready, TimeProvider? clock = null, Func<string?>? authorizationError = null)
    {
        this.hardware = hardware; this.ready = ready; this.authorizationError = authorizationError;
        this.clock = clock ?? TimeProvider.System;
        if (hardware is not null) hardware.SampleCaptured += OnSample;
    }
    public long Start(int channel, bool zero)
    {
        if (authorizationError?.Invoke() is { } denied) throw new Nl.Torque.Licensing.LicenseAuthorizationException(denied);
        if (channel is < 0 or > 5) throw new ArgumentException("通道无效。");
        if (hardware is null || !ready(channel)) throw new InvalidOperationException("采集设备未运行或通道未就绪，无法采集标定点。");
        lock (gate)
        {
            if (active is not null) throw new InvalidOperationException("已有标定点正在采集，请等待完成。");
            if (zero) InvalidateZero(channel);
            if (jobs.Count >= 1024) jobs.Remove(jobs.Keys.Min());
            var job = new Capture { Id = ++nextId, Channel = channel, Seconds = zero ? 10 : 1, LastArrival = clock.GetTimestamp() };
            jobs[job.Id] = job;
            active = job;
            _ = Run(job);
            return job.Id;
        }
    }
    private void OnSample(SensorSample sample)
    {
        lock (gate)
        {
            var job = active;
            if (job is null || job.Samples is not { } samples) return;
            if (authorizationError?.Invoke() is { } denied) { job.Invalid = true; job.Error = denied; return; }
            if (sample.State != 1 || (sample.ReadyMask & (1u << job.Channel)) == 0 || sample.TimestampNs == 0 ||
                sample.Channels.Length <= job.Channel || !double.IsFinite(sample.Channels[job.Channel]) ||
                (job.LastTimestamp != 0 && sample.TimestampNs <= job.LastTimestamp) ||
                (job.HasDropped && sample.DroppedSamplesKnown && sample.DroppedSamples != job.Dropped)) { job.Invalid = true; return; }
            job.LastTimestamp = sample.TimestampNs; job.Dropped = sample.DroppedSamples; job.HasDropped = sample.DroppedSamplesKnown;
            job.LastArrival = clock.GetTimestamp();
            samples.Add(sample.Channels[job.Channel]);
            job.Count++;
        }
    }
    private async Task Run(Capture job)
    {
        var started = clock.GetTimestamp();
        try
        {
            while (clock.GetElapsedTime(started) < TimeSpan.FromSeconds(job.Seconds))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), clock);
                var online = ready(job.Channel);
                lock (gate)
                {
                    if (authorizationError?.Invoke() is { } denied) { job.Invalid = true; job.Error = denied; }
                    if (!online || clock.GetElapsedTime(job.LastArrival) > TimeSpan.FromSeconds(2)) job.Invalid = true;
                    if (job.Error is not null) break;
                }
            }
            List<double>? samples;
            lock (gate)
            {
                samples = job.Invalid ? null : job.Samples;
                job.Samples = null;
            }

            // Sort the finished window away from the acquisition callback and status lock.
            var quality = samples is { Count: > 0 } ? Analyze(samples) : null;
            lock (gate)
            {
                job.Quality = quality;
                if (job.Invalid || quality is null)
                    job.Error ??= InvalidSamples;
                else if (quality.StandardDeviation is not double deviation || deviation > MaximumStandardDeviationNm)
                    job.Error = UnstableSamples;
                job.State = job.Error is null ? "completed" : "failed";
                if (job.State == "completed")
                {
                    job.CapturedAt = clock.GetUtcNow();
                    if (job.Seconds == 10) zeroCaptures[job.Channel] = job.Id;
                }
                active = null;
            }
        }
        catch (Exception) { lock (gate) { job.Samples = null; job.State = "failed"; job.Error = "采样状态不可用，请重新采集。"; active = null; } }
    }

    private static CaptureQuality Analyze(List<double> samples)
    {
        samples.Sort();
        var lower = Percentile(samples, 0.01);
        var upper = Percentile(samples, 0.99);
        var first = 0;
        while (first < samples.Count && samples[first] < lower) first++;
        var end = samples.Count;
        while (end > first && samples[end - 1] > upper) end--;

        var retained = end - first;
        var removed = samples.Count - retained;
        if (retained == 0) return new(null, null, removed);

        double sum = 0;
        for (var i = first; i < end; i++) sum += samples[i];
        var mean = sum / retained;
        if (!double.IsFinite(mean)) return new(null, null, removed);

        // The confirmed FT6A torque range is expressed in N·m. Use the card's
        // engineering values here, before applying any software calibration.
        double squaredDeviations = 0;
        for (var i = first; i < end; i++)
        {
            var difference = samples[i] - mean;
            squaredDeviations += difference * difference;
        }
        var deviation = Math.Sqrt(squaredDeviations / retained);
        return new(mean, double.IsFinite(deviation) ? deviation : null, removed);
    }

    private static double Percentile(List<double> sorted, double fraction)
    {
        var rank = (sorted.Count - 1) * fraction;
        var first = (int)rank;
        var last = (int)Math.Ceiling(rank);
        if (sorted[first] == sorted[last]) return sorted[first];
        var weight = rank - first;
        return sorted[first] * (1 - weight) + sorted[last] * weight;
    }
    public object Status(long id)
    {
        lock (gate)
        {
            if (!jobs.TryGetValue(id, out var job)) throw new ArgumentException("采集任务不存在或已过期。");
            return new
            {
                id = job.Id, state = job.State, channel = job.Channel, count = job.Count,
                raw = job.State == "completed" ? job.Quality?.Mean : null,
                mean = job.Quality?.Mean, standardDeviation = job.Quality?.StandardDeviation,
                removedCount = job.Quality?.RemovedCount, error = job.Error
            };
        }
    }
    public bool IsCapturing(int channel) { lock (gate) return active?.Channel == channel; }
    public bool Busy { get { lock (gate) return active is not null; } }
    public Reading Completed(long id)
    {
        lock (gate)
        {
            if (!jobs.TryGetValue(id, out var job) || job.State != "completed" || job.Quality?.Mean is not double mean)
                throw new ArgumentException("标定点未完成、采集失败或已失效，请重新采集。");
            return new(job.Id, job.Channel, job.Seconds == 10, mean, job.CapturedAt);
        }
    }
    public bool HasCompletedZero(int channel, long id) { lock (gate) return id > 0 && zeroCaptures.GetValueOrDefault(channel) == id; }
    public void InvalidateZero(int channel)
    {
        lock (gate)
        {
            zeroCaptures.Remove(channel);
            foreach (var id in jobs.Where(x => x.Value.Channel == channel).Select(x => x.Key).ToArray()) jobs.Remove(id);
            if (active?.Channel == channel) active.Invalid = true;
        }
    }
    public void Dispose() { if (hardware is not null) hardware.SampleCaptured -= OnSample; }
}
