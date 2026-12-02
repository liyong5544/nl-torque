namespace Nl.Torque.SignalProcessing;

/// <summary>Maximum magnitude over the complete measurement; ties retain the first sample and sign.</summary>
public sealed class MaximumTorqueAlgorithm
{
    private readonly double minimumPeak;
    private double value;
    private long index = -1, lastIndex = -1;
    public MaximumTorqueAlgorithm(double target)
    {
        if (!double.IsFinite(target) || target <= 0) throw new ArgumentOutOfRangeException(nameof(target));
        minimumPeak = target * .5;
    }
    public PeakResult Current => new(value, index, index >= 0 && Math.Abs(value) > minimumPeak,
        index < 0 || Math.Abs(value) <= minimumPeak ? "未达到有效峰值门槛" : null);
    public void Append(double sample, long sampleIndex)
    {
        if (!double.IsFinite(sample)) throw new ArgumentOutOfRangeException(nameof(sample));
        if (sampleIndex < 0 || sampleIndex <= lastIndex) throw new ArgumentOutOfRangeException(nameof(sampleIndex));
        lastIndex = sampleIndex;
        if (index < 0 || Math.Abs(sample) > Math.Abs(value)) { value = sample; index = sampleIndex; }
    }
    public static PeakResult Evaluate(IEnumerable<double> samples, double target)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var algorithm = new MaximumTorqueAlgorithm(target);
        long index = 0; foreach (var value in samples) algorithm.Append(value, index++);
        return algorithm.Current;
    }
}
