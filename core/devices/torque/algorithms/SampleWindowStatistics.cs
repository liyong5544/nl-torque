namespace Nl.Torque.SignalProcessing;

public readonly record struct ObservedSample(double Time, double Raw, double? Value);
public sealed record SampleStatistics(double? Rate, double? Raw, double? Value, double? Minimum, double? Maximum, double? StandardDeviation);

public static class SampleWindowStatistics
{
    // Diagnostic display uses population deviation over the visible time window.
    // Capability reports separately use sample deviation across test results.
    public static SampleStatistics Calculate(IReadOnlyList<ObservedSample> samples, double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) throw new ArgumentException("统计窗口无效。");
        if (samples.Count == 0) return new(null, null, null, null, null, null);
        var latest = samples[^1];
        int rawCount = 0, count = 0; double first = latest.Time, mean = 0, m2 = 0, min = double.PositiveInfinity, max = double.NegativeInfinity;
        foreach (var sample in samples)
        {
            if (sample.Time < latest.Time - seconds) continue;
            if (rawCount++ == 0) first = sample.Time;
            if (sample.Value is not double value || !double.IsFinite(value)) continue;
            count++; var delta = value - mean; mean += delta / count; m2 += delta * (value - mean);
            min = Math.Min(min, value); max = Math.Max(max, value);
        }
        double? Finite(double value) => double.IsFinite(value) ? value : null;
        return new(rawCount > 1 && latest.Time > first ? Finite((rawCount - 1) / (latest.Time - first)) : null,
            Finite(latest.Raw), latest.Value is double current ? Finite(current) : null,
            count > 0 ? Finite(min) : null, count > 0 ? Finite(max) : null,
            count > 0 ? Finite(Math.Sqrt(Math.Max(0, m2 / count))) : null);
    }
}
