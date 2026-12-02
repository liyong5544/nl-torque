using Nl.Torque.Models;

namespace Nl.Torque.Services;

/// <summary>Judges measurements without altering recorded values or waveforms.</summary>
public static class TorqueJudgement
{
    public static bool IsWithinLimits(double value, double lower, double upper, double epsilon) =>
        double.IsFinite(value) && double.IsFinite(lower) && double.IsFinite(upper) &&
        double.IsFinite(epsilon) && epsilon >= 0 && lower <= upper &&
        value >= lower - epsilon && value <= upper + epsilon;

    public static double EpsilonNm(bool useKgfCentimetres) =>
        0.001 * (useKgfCentimetres ? TorqueUnits.NewtonMetresPerKgfCentimetre : 1);

    /// <summary>
    /// Judges an explicit measurement. Future drivers can supply their independently
    /// defined angle result in <see cref="TestRecord.MeasuredAngleDegrees"/>; angle
    /// waveform samples alone are not a measured-angle result and are never inferred here.
    /// </summary>
    public static string Evaluate(TestRecord record, bool useKgfCentimetres, string? acquisitionError = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (acquisitionError is not null) return "采集异常";
        if (!record.PeakValid) return "不合格";

        var torquePasses = record.TorqueLowerLimit is double lower && record.TorqueUpperLimit is double upper &&
            IsWithinLimits(Math.Abs(record.ResultValue), lower, upper, EpsilonNm(useKgfCentimetres));
        var angleTarget = record.AngleTargetDegrees;
        var angleTolerance = record.AngleTolerancePercent;
        if (angleTarget is null && angleTolerance is null) return torquePasses ? "合格" : "不合格";
        if (angleTarget is not double target || angleTolerance is not double tolerance ||
            !ToolRecord.IsValidAngleRange(target, tolerance) ||
            record.MeasuredAngleDegrees is not double angle || !double.IsFinite(angle)) return "角度未判定";
        var anglePasses = IsWithinLimits(angle, target * (1 - tolerance / 100),
            target * (1 + tolerance / 100), 0.001);
        return torquePasses && anglePasses ? "合格" : "不合格";
    }
}
