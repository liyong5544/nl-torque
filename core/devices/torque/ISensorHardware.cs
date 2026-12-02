namespace Nl.Torque.Sensors;

// Platform-specific acquisition and card configuration only. Samples are raw
// card values, not software-calibrated torque or UI-downsampled points.
public readonly record struct SensorSample(int State, uint ReadyMask, ulong TimestampNs, ulong DroppedSamples, double[] Channels, bool DroppedSamplesKnown = true);
public readonly record struct SensorConfiguration(double Sensitivity, double Range);
// Input configuration readback used by software calibration. Mode 1 retains the
// manufacturer's matrix; values are the original card PDO values, not sensor.Convert.
public sealed record CalibrationInputConfiguration(SensorConfiguration Values, int Mode, double[] Matrix)
{
    public bool IsMatrix => Mode == 1;
    public bool Valid => double.IsFinite(Values.Range) && Values.Range > 0 &&
        (Mode == 0 ? double.IsFinite(Values.Sensitivity) && Values.Sensitivity > 0 :
         Mode == 1 && Matrix is { Length: 6 } && Matrix.All(double.IsFinite));
    public string MatrixMethod(int channel) => "matrix-raw-zero-linear:" +
        System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { channel, Mode, Values.Range, Matrix })));
    public bool MatchesCalibration(Nl.Torque.Models.TorqueSensorProfile sensor)
    {
        if (IsMatrix) return Valid && sensor.CalibrationMethod == MatrixMethod(sensor.Channel);
        return Mode == 0 && Valid && !sensor.CalibrationMethod.StartsWith("matrix-raw-zero-linear:", StringComparison.Ordinal) &&
            double.IsFinite(sensor.RatedOutput) && sensor.RatedOutput > 0 &&
            Math.Abs(Values.Sensitivity - sensor.RatedOutput) <= Math.Max(1e-6, Math.Abs(sensor.RatedOutput) * 1e-5) &&
            Math.Abs(Values.Range - Math.Max(Math.Abs(sensor.RangeMinimum), Math.Abs(sensor.RangeMaximum))) <= 1e-4;
    }
    public bool SameMatrix(CalibrationInputConfiguration other) => IsMatrix && other.IsMatrix &&
        Valid && other.Valid && Values.Range == other.Values.Range && Matrix.SequenceEqual(other.Matrix);
}
public readonly record struct ConfigurationResult(bool Succeeded, bool Uncertain, bool Changed,
    SensorConfiguration Previous, SensorConfiguration Actual, string? Error);

public sealed record EepromSaveResult(bool? Saved, bool Attempted, bool AcquisitionRestored,
    uint? CounterBefore, uint? CounterAfter, string? Error);

public interface ISensorHardware : IDisposable
{
    event Action<SensorSample>? SampleCaptured;
    Task<int> StartAsync(string configurationPath);
    Task StopAsync();
    Task<SensorConfiguration> ReadConfigurationAsync(int channel);
    async Task<CalibrationInputConfiguration> ReadCalibrationInputAsync(int channel) =>
        new(await ReadConfigurationAsync(channel), 0, []);
    Task<EepromSaveResult> SaveEepromAsync() => throw new InvalidOperationException("当前驱动不支持 EEPROM 保存，请更新完整运行包。");
    Task<ConfigurationResult> WriteConfigurationAsync(int channel, SensorConfiguration configuration);
}
