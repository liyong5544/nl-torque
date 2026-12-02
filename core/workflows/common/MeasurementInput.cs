using Nl.Torque.Services;
using System.Text.Json.Serialization;

// Shared input conversion; each business owns its allowed ranges and limit policy.
public static class MeasurementInput
{
    public static double NewtonMetres(double value, string unit)
    {
        var result = unit switch { "N·m" => value, "kgf·cm" => value * TorqueUnits.NewtonMetresPerKgfCentimetre,
            _ => throw new ArgumentException("扭矩单位无效。") };
        if (!double.IsFinite(result)) throw new ArgumentException("测量参数必须为有限数值。");
        return result;
    }
}

[JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
public sealed class LimitPreviewRequest
{
    public double Target { get; set; }
    public double Tolerance { get; set; }
    public string Unit { get; set; } = "N·m";
    public bool UseDefaultTolerance { get; set; }
}
public sealed record MeasurementLimits(double Lower, double Upper);
