using Nl.Torque.Models;
using Nl.Torque.Sensors;

public static class StartupSensorConfiguration
{
    public static void Replay(IEnumerable<TorqueSensorProfile> profiles,
        Func<int, CalibrationInputConfiguration> read,
        Func<int, SensorConfiguration, ConfigurationResult> write,
        Action<int> setStructuralMode,
        Action<TorqueSensorProfile, TorqueSensorProfile> save)
    {
        const int channelCount = 6;
        var saved = new TorqueSensorProfile?[channelCount];
        var configured = new SensorConfiguration?[channelCount];
        foreach (var profile in profiles)
        {
            var channel = profile.Channel;
            if (channel is < 0 or >= channelCount || saved[channel] is not null)
                throw new InvalidOperationException($"CH{channel}启动配置通道无效或重复。");
            saved[channel] = profile;
            if (profile.RatedOutput == 0) continue;
            var values = new SensorConfiguration((float)profile.RatedOutput,
                (float)Math.Max(Math.Abs(profile.RangeMinimum), Math.Abs(profile.RangeMaximum)));
            if (!UsableInStructuralMode(values))
                throw new InvalidOperationException($"CH{channel}启动参数无效，未写入EtherCAT。");
            configured[channel] = values;
        }

        var inputs = new CalibrationInputConfiguration[channelCount];
        for (var channel = 0; channel < channelCount; channel++)
        {
            var input = read(channel);
            if (!input.Valid)
                throw new InvalidOperationException($"CH{channel}启动读取无效，未写入EtherCAT。");
            if (configured[channel] is null && !UsableInStructuralMode(input.Values))
                throw new InvalidOperationException($"CH{channel}卡上灵敏度或量程不可用于结构解耦，请先配置传感器参数。");
            inputs[channel] = input;
        }

        for (var channel = 0; channel < channelCount; channel++)
        {
            var profile = saved[channel];
            var input = inputs[channel];
            var replayParameters = configured[channel] is not null;
            var expected = configured[channel] ?? input.Values;
            var invalidate = profile is not null &&
                (input.IsMatrix || !SameValues(input.Values, expected) ||
                 profile.CalibrationMethod == "hardware-config-unknown" ||
                 profile.CalibrationMethod.StartsWith("matrix-raw-zero-linear:", StringComparison.Ordinal));
            var journal = profile;
            if (invalidate)
            {
                journal = profile!.Copy();
                journal.InvalidateHardwareCalibration(uncertain: true);
                save(profile!, journal);
            }
            if (replayParameters)
            {
                var result = write(channel, expected);
                if (!result.Succeeded)
                    throw new InvalidOperationException(result.Error ?? $"CH{channel}启动写入失败。");
            }
            else if (input.IsMatrix)
                setStructuralMode(channel);
            if (replayParameters || input.IsMatrix)
                input = read(channel);
            if (!input.Valid || input.Mode != 0 || !SameValues(input.Values, expected))
                throw new InvalidOperationException($"CH{channel}启动参数回读不一致，未进入OP。");
            if (invalidate)
            {
                var updated = journal!.Copy();
                updated.InvalidateHardwareCalibration();
                save(journal, updated);
            }
        }
    }

    private static bool UsableInStructuralMode(SensorConfiguration values) =>
        float.IsFinite((float)values.Sensitivity) && (float)values.Sensitivity > 0 &&
        float.IsFinite((float)values.Range) && (float)values.Range > 0;

    private static bool SameValues(SensorConfiguration left, SensorConfiguration right) =>
        (float)left.Sensitivity == (float)right.Sensitivity && (float)left.Range == (float)right.Range;
}
