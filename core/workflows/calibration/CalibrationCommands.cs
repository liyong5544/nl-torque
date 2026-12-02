using System.Text.Json.Serialization;

[JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
public sealed class CalibrationChannelRequest { public int Channel { get; set; } = -1; }

[JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
public sealed class CalibrationCalculateRequest
{
    public int Channel { get; set; } = -1;
    public long[] CaptureIds { get; set; } = [];
    public int ValidDays { get; set; } = 365;
}
public sealed class CalibrationSaveRequest
{
    public int Channel { get; set; } = -1;
    public string CalculationId { get; set; } = "";
}
public sealed record CalibrationFit(string CalculationId, double Slope, double Offset, double Zero,
    DateTime CalibrationDate, DateTime ValidUntil, IReadOnlyList<CalibrationFitPoint> Points);
public sealed record CalibrationFitPoint(int Sequence, double Standard, double Raw, double Calculated, double Error);
