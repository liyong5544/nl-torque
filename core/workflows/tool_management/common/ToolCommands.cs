using System.Text.Json.Serialization;

[JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
public sealed class ToolWrite
{
    public string Unit { get; set; } = "N·m";
    public int MeasurementDurationMs { get; set; } = 200;
    public double PeakSensitivity { get; set; } = .05;
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Serial { get; set; } = "";
    public string Type { get; set; } = "";
    public int Channel { get; set; }
    public string Mode { get; set; } = "";
    public double Target { get; set; }
    public double ThresholdPercent { get; set; }
    public double Tolerance { get; set; }
    public ToolAngleWrite? Angle { get; set; }
    public int CalibrationDays { get; set; }
    public int Filter { get; set; }
    public bool Invert { get; set; }
    public bool InspectionEnabled { get; set; }
    public string ProductionLine { get; set; } = "";
}
[JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
public sealed class ToolAngleWrite
{
    public double? TargetDegrees { get; set; }
    public double? TolerancePercent { get; set; }
}
public sealed class ToolTypeWrite
{
    public string Action { get; set; } = "";
    public string Name { get; set; } = "";
    public string OldName { get; set; } = "";
    public string Image { get; set; } = "";
}

