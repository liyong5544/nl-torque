using Nl.Torque.Sensors;
using Nl.Torque.SignalProcessing;

// A bounded observer of hardware samples; UI actions never start or stop hardware.
public sealed class SensorLiveBuffer : IDisposable
{
    public sealed record DisplayGap(long After, long Through);
    private const int Capacity = 60000;
    private readonly object gate = new();
    private readonly Entry?[] samples = new Entry?[Capacity];
    private readonly ISensorHardware? hardware;
    private long sequence;
    private sealed record Entry(long Sequence, double Seconds, uint ReadyMask, double[] Channels);

    public SensorLiveBuffer(ISensorHardware? hardware)
    {
        this.hardware = hardware;
        if (hardware is not null) hardware.SampleCaptured += Capture;
    }
    private void Capture(SensorSample sample)
    {
        if (sample.State != 1 || sample.TimestampNs == 0 || sample.Channels.Length < 6) return;
        lock (gate)
        {
            var next = ++sequence;
            samples[(int)((next - 1) % Capacity)] = new Entry(next, sample.TimestampNs / 1_000_000_000d, sample.ReadyMask, (double[])sample.Channels.Clone());
        }
    }
    public object Read(int channel, long after, bool running, uint readyMask, Nl.Torque.Models.TorqueSensorProfile? sensor, long statisticsAfter = 0, IReadOnlyList<DisplayGap>? gaps = null)
    {
        var ready = running && (readyMask & (1u << channel)) != 0;
        var calibrated = sensor is not null && !sensor.RequiresHardwareCalibration && sensor.CalibrationDate.HasValue &&
            sensor.CalibrationValidUntil.HasValue && sensor.CalibrationValidUntil.Value.Date >= Nl.Torque.Services.BeijingClock.Today;
        Entry[] snapshot;
        long cursor, first, returnStart;
        lock (gate)
        {
            cursor = sequence;
            first = Math.Max(1, cursor - Capacity + 1);
            var start = after >= cursor ? cursor + 1 : Math.Max(Math.Max(first, after + 1), cursor - 6000 + 1);
            returnStart = start;
            var statisticsStart = Math.Max(first, statisticsAfter + 1);
            var leadStart = Math.Max(first, Math.Min(start, statisticsStart) - MovingAverageFilter.NormalizeWindow(sensor?.FilterWindowSize ?? 1) + 1);
            var found = new List<Entry>();
            if (ready) for (var i = leadStart; i <= cursor; i++)
            {
                var item = samples[(int)((i - 1) % Capacity)];
                if (item is not null && item.Sequence == i) found.Add(item);
            }
            snapshot = found.ToArray();
        }
        // Include the previous window's raw samples so each response uses the
        // same filter as continuous processing; never filter UI-downsampled data.
        var filter = new MovingAverageFilter();
        var processed = new List<(long Sequence, double Seconds, double Raw, double? Value)>();
        foreach (var sample in snapshot)
        {
            var raw = sample.Channels[channel];
            if ((sample.ReadyMask & (1u << channel)) == 0 || !double.IsFinite(raw)) { filter.Reset(); continue; }
            double? value = null;
            var converted = sensor?.Convert(raw) ?? raw;
            if (double.IsFinite(converted)) value = filter.Apply(converted, sensor?.FilterWindowSize ?? 1);
            else filter.Reset();
            processed.Add((sample.Sequence, sample.Seconds, raw, value));
        }
        var points = processed.Where(s => s.Sequence >= returnStart).Select(s => new { seq = s.Sequence, t = s.Seconds, raw = s.Raw, value = s.Value }).ToArray();
        var observed = processed.Where(s => s.Sequence > statisticsAfter && !(gaps?.Any(g => s.Sequence > g.After && s.Sequence <= g.Through) ?? false))
            .Select(s => new ObservedSample(s.Seconds, s.Raw, s.Value)).ToArray();
        var statistics = new[] { .5, 1, 2, 5, 10, 20 }.ToDictionary(window => window.ToString(System.Globalization.CultureInfo.InvariantCulture),
            window => SampleWindowStatistics.Calculate(observed, window));
        return new {
            running, ready, calibrated, cursor,
            lost = after > 0 && (after < first - 1 || cursor - after > 6000),
            slope = sensor?.CalibrationSlope,
            zero = sensor?.ZeroRawOffset,
            offset = sensor?.CalibrationOffset,
            filter = sensor?.FilterWindowSize ?? 1,
            range = sensor is null ? (double?)null : Math.Max(Math.Abs(sensor.RangeMinimum), Math.Abs(sensor.RangeMaximum)),
            points, statistics
        };
    }

    public void Dispose() { if (hardware is not null) hardware.SampleCaptured -= Capture; }
}
