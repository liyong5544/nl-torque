namespace Nl.Torque.SignalProcessing;

/// <summary>Post-measurement chronological peak/valley/recovery search, using the candidate peak as both percentage bases.</summary>
public static class FirstPeakTorqueAlgorithm
{
    public static bool IsValidSensitivity(double sensitivity) => sensitivity is .025 or .05 or .10;
    public static PeakResult Evaluate(IEnumerable<double> samples, double target, double sensitivity = .05)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (!double.IsFinite(target) || target <= 0) throw new ArgumentOutOfRangeException(nameof(target));
        if (!IsValidSensitivity(sensitivity)) throw new ArgumentOutOfRangeException(nameof(sensitivity));
        double peak = 0, signedPeak = 0, valley = 0;
        long candidateIndex = -1, index = -1;
        bool dropped = false;
        foreach (var value in samples)
        {
            index++;
            if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(samples));
            var magnitude = Math.Abs(value);
            if (candidateIndex < 0)
            {
                if (magnitude > target * .5) { peak = valley = magnitude; signedPeak = value; candidateIndex = index; }
                continue;
            }
            if (!dropped)
            {
                if (magnitude > peak) { peak = valley = magnitude; signedPeak = value; candidateIndex = index; }
                else
                {
                    valley = Math.Min(valley, magnitude);
                    if (peak - valley > peak * sensitivity) dropped = true;
                }
            }
            else
            {
                valley = Math.Min(valley, magnitude);
                if (magnitude - valley > peak * sensitivity) return new(signedPeak, candidateIndex, true);
            }
        }
        return new(0, -1, false, "未检测到有效第一峰值");
    }
}
