namespace Nl.Torque.Models;

public sealed class TorqueSensorProfile
{
    public int Channel { get; set; }
    public string SensorType { get; set; } = "扭矩传感器";
    public string Name { get; set; } = "";
    public string Model { get; set; } = "";
    public string SerialNumber { get; set; } = "";
    public string Manufacturer { get; set; } = "";
    public double RangeMinimum { get; set; } = -100;
    public double RangeMaximum { get; set; } = 100;
    public string Unit { get; set; } = "N·m";
    public double RatedOutput { get; set; }
    public double? AccuracyPercent { get; set; }
    public double ExcitationVoltage { get; set; } = 10;
    public double CalibrationSlope { get; set; } = 1;
    public double CalibrationOffset { get; set; } = 0;
    public string CalibrationMethod { get; set; } = "legacy";
    public bool RequiresHardwareCalibration => CalibrationMethod is
        "hardware-config-changed" or "hardware-config-unknown";

    public void InvalidateHardwareCalibration(bool uncertain = false)
    {
        CalibrationDate = CalibrationValidUntil = null;
        CalibrationSlope = 1;
        CalibrationOffset = ZeroRawOffset = 0;
        CalibrationZeroRaw = CalibrationMaximum = null;
        ZeroDriftDate = null;
        CalibrationMethod = uncertain ? "hardware-config-unknown" : "hardware-config-changed";
    }
    // Historical fit metadata; routine zero drift changes only ZeroRawOffset.
    public double? CalibrationZeroRaw { get; set; }
    public double? CalibrationMaximum { get; set; }
    public double ZeroRawOffset { get; set; }
    public DateTime? ZeroDriftDate { get; set; }
    public DateTime? CalibrationDate { get; set; }
    public DateTime? CalibrationValidUntil { get; set; }
    public int FilterWindowSize { get; set; } = Nl.Torque.SignalProcessing.MovingAverageFilter.DefaultWindowSize;
    public string FilterName => FilterWindowSize == 1
        ? "无滤波" : $"移动平均值滤波-{FilterWindowSize}点";

    public string ChannelName => $"CH{Channel}";
    public string Identifier => string.IsNullOrWhiteSpace(SerialNumber) ? Name : SerialNumber;
    public string RangeText =>
        Services.TorqueUnits.Format(Math.Max(Math.Abs(RangeMinimum), Math.Abs(RangeMaximum)));
    public string DisplayName => $"扭矩-{ChannelName}-{RangeText}";
    public string NavigationName => DisplayName;
    public string AccuracyText => AccuracyPercent is { } accuracy
        ? $"{accuracy:0.###} %FS" : "--";
    // Signed calibration coefficients are the sole sensor-to-torque transform.
    // Tool-specific signal inversion is applied later in the test session.
    public double Convert(double raw) =>
        CalibrationSlope * (raw - ZeroRawOffset) + CalibrationOffset;

    internal static bool ConversionSelfTest()
    {
        var sensor = new TorqueSensorProfile
        {
            ZeroRawOffset = 4,
            CalibrationSlope = 2.5,
            CalibrationOffset = -1.25
        };
        var rawValues = new[] { -10d, 0d, 4d, 10d };
        var normalValues = rawValues.Select(sensor.Convert).ToArray();
        if (Math.Abs(sensor.Convert(10) - 13.75) >= 1e-12) return false;

        // A negative-polarity calibration includes the sign of both K and B,
        // not the zero-raw offset. It must preserve sign across the full range.
        sensor.CalibrationSlope *= -1;
        sensor.CalibrationOffset *= -1;
        return rawValues.Select((raw, index) =>
            Math.Abs(sensor.Convert(raw) + normalValues[index]) < 1e-12).All(value => value);
    }

    public TorqueSensorProfile Copy() => (TorqueSensorProfile)MemberwiseClone();
    // Include persisted mutable fields only; display units must not affect concurrency checks.
    public string CalibrationRevision() => System.Text.Json.JsonSerializer.Serialize(this,
        new System.Text.Json.JsonSerializerOptions { IgnoreReadOnlyProperties = true });
}

public sealed class CalibrationPoint
{
    public int Sequence { get; set; }
    public string RecommendedPercent { get; set; } = "自定义";
    public double StandardTorque { get; set; }
    public bool HasReading { get; set; }
    public string Phase { get; set; } = "加载";
    public DateTime? CapturedAt { get; set; }
    public double RawValue { get; set; }
    public double ZeroAdjustedRawValue { get; set; }
    public double CalculatedTorque { get; set; }
    public double Error { get; set; }
}
