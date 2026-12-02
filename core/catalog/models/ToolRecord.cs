using Nl.Torque.Services;

namespace Nl.Torque.Models;

public sealed class ToolRecord
{
    public const string PulseToolType = "油压脉冲";
    public const double DefaultPulseLowerLimit = 20;
    public const double DefaultPulseUpperLimit = 24;
    public const double DefaultAngleTolerancePercent = 3;
    public bool IsPulseTool => string.Equals(Type, PulseToolType, StringComparison.Ordinal);
    public string TypeDisplayName => IsPulseTool ? "油压脉冲·串口" : Type;
    public static bool AreValidPulseLimits(double lower, double upper) =>
        double.IsFinite(lower) && double.IsFinite(upper) && lower >= 0 && upper > lower;
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string SerialNumber { get; set; } = "";
    public string Type { get; set; } = "卡塔扳手";
    public bool InspectionEnabled { get; set; }
    public string ProductionLine { get; set; } = "";
    public string Sensor { get; set; } = "CH3";
    public string TestMode { get; set; } = "第一峰值";
    public bool InvertTorque { get; set; }
    public int MeasurementDurationMs { get; set; } = 200;
    public double PeakSensitivity { get; set; } = .05;
    public int FilterWindowSize { get; set; } = 40;
    public string SignalPolarityText => InvertTorque ? "反向（负值）" : "正向（正值）";
    public string Unit { get; set; } = "N·m";
    public double Threshold { get; set; }
    public double Target { get; set; }
    public double Tolerance { get; set; }
    public double UpperLimit { get; set; }
    public double LowerLimit { get; set; }
    public double? TorqueTolerancePercent => GetTorqueTolerancePercent(Target, LowerLimit, UpperLimit);

    public static double? GetTorqueTolerancePercent(double? target, double? lowerLimit, double? upperLimit)
    {
        if (target is not double value || !double.IsFinite(value) || value <= 0 ||
            lowerLimit is not double lower || upperLimit is not double upper) return null;
        var below = (value - lower) / value * 100;
        var above = (upper - value) / value * 100;
        return double.IsFinite(below) && below is >= 0 and < 100 && Math.Abs(below - above) < 1e-7 ? below : null;
    }
    public double? AngleTargetDegrees { get; set; }
    public double? AngleTolerancePercent { get; set; }
    public static bool IsValidAngleRange(double target, double tolerancePercent) =>
        double.IsFinite(target) && target > 0 && double.IsFinite(tolerancePercent) &&
        tolerancePercent is >= 0 and < 100 && double.IsFinite(target * (1 + tolerancePercent / 100));
    public int CalibrationDays { get; set; } = 180;
    public DateTime CalibrationDate { get; set; } = BeijingClock.Today;
    public DateTime CreatedAt { get; set; } = BeijingClock.Now.DateTime;

    public DateTime CalibrationDue => CalibrationDate.AddDays(CalibrationDays);
    public string CalibrationStatus => IsPulseTool ? "--" : CalibrationDue < BeijingClock.Today
        ? "已过期"
        : CalibrationDue <= BeijingClock.Today.AddDays(30) ? "即将到期" : "正常";

    public ToolRecord Copy() => (ToolRecord)MemberwiseClone();
}
