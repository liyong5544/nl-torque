using System.Text.Json.Serialization;

namespace Nl.Torque.Models;

public sealed class TestRecord
{
    public const string ManualOrigin = "manual";
    public const string AutomaticOrigin = "automatic";
    public const string PulseOrigin = "pulse";

    public string RecordingKey { get; set; } = Guid.NewGuid().ToString("N");
    public bool PeakValid { get; set; } = true;
    public string? PeakError { get; set; }
    public string? TestOrigin { get; set; }
    [JsonIgnore] public bool IsAutomaticTest =>
        string.Equals(TestOrigin, AutomaticOrigin, StringComparison.Ordinal);
    public bool IsPulseMeasurement => string.Equals(TestMode, ToolRecord.PulseToolType, StringComparison.Ordinal) ||
        string.Equals(TestOrigin, PulseOrigin, StringComparison.Ordinal);
    public double? TorqueTarget { get; set; }
    public double? TorqueLowerLimit { get; set; }
    public double? TorqueUpperLimit { get; set; }
    public double? AngleTargetDegrees { get; set; }
    public double? AngleTolerancePercent { get; set; }
    public double? MeasuredAngleDegrees { get; set; }
    // Null identifies records written before display-unit judgement was introduced.
    public bool? JudgementUsesKgfCentimetres { get; set; }
    public double? PulseLowerLimit { get; set; }
    public double? PulseUpperLimit { get; set; }
    public bool HasPulseLimits => IsPulseMeasurement && PulseLowerLimit is double lower &&
        PulseUpperLimit is double upper && ToolRecord.AreValidPulseLimits(lower, upper);
    public bool? PulseWithinLimits => HasPulseLimits
        ? double.IsFinite(ResultValue) && ResultValue >= PulseLowerLimit!.Value && ResultValue <= PulseUpperLimit!.Value
        : null;
    public bool IsSelected { get; set; }
    public long Id { get; set; }
    public long ToolId { get; set; }
    public string ToolName { get; set; } = "";
    public string SerialNumber { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset EndedAt { get; set; }
    public string TestMode { get; set; } = "第一峰值";
    public int Channel { get; set; }
    public long SamplePeriodMicroseconds { get; set; }
    public double SampleRateHz { get; set; }
    public long DroppedSamples { get; set; }
    public double ResultValue { get; set; }
    public string DisplayResultValue => IsPulseMeasurement ? Services.TorqueUnits.FormatSignificant(ResultValue) : Services.TorqueUnits.Format(ResultValue);
    [JsonIgnore] public double? ReportTargetValue => IsPulseMeasurement
        ? HasPulseLimits
            ? PulseLowerLimit!.Value + (PulseUpperLimit!.Value - PulseLowerLimit.Value) / 2
            : null
        : TorqueTarget;
    [JsonIgnore] public double? ReportUpperLimit => IsPulseMeasurement
        ? HasPulseLimits ? PulseUpperLimit : null
        : TorqueUpperLimit;
    [JsonIgnore] public double? ReportLowerLimit => IsPulseMeasurement
        ? HasPulseLimits ? PulseLowerLimit : null
        : TorqueLowerLimit;
    [JsonIgnore] public string DisplayReportTargetValue => FormatReportValue(ReportTargetValue);
    [JsonIgnore] public string DisplayReportUpperLimit => FormatReportValue(ReportUpperLimit);
    [JsonIgnore] public string DisplayReportLowerLimit => FormatReportValue(ReportLowerLimit);
    [JsonIgnore] public string DisplayResult => IsPulseMeasurement ? PulseWithinLimits switch
    {
        true => "合格",
        false => "不合格",
        null => "未设限"
    } : Result;
    public int SampleCount { get; set; }
    public double? Cm { get; set; }
    public double? Cmk { get; set; }
    public string Result { get; set; } = "未判定";

    private string FormatReportValue(double? value)
    {
        if (value is not { } number || !double.IsFinite(number)) return "--";
        return IsPulseMeasurement
            ? Services.TorqueUnits.FormatSignificant(number)
            : Services.TorqueUnits.Format(number);
    }
}
