using Nl.Torque.Models;
using Nl.Torque.Services;
using Nl.Torque.Sensors;

public sealed class SensorConfigurationWorkflow(string storePath, Func<int, bool> isCapturing, Action refreshSensors, Action<int>? invalidateCapture = null, ISensorHardware? hardware = null)
{
    private int operating;
    public bool Busy => Volatile.Read(ref operating) != 0;
    private async Task<T> Exclusive<T>(int channel, Action authorize, Func<Task<T>> action)
    {
        authorize();
        if (channel is < 0 or > 5) throw new ArgumentException("通道无效。");
        if (Interlocked.CompareExchange(ref operating, 1, 0) != 0) throw new InvalidOperationException("正在读写EtherCAT，请稍后再试。");
        try
        {
            if (isCapturing(channel)) throw new InvalidOperationException("请先结束测试或标定，再读写EtherCAT。");
            if (hardware is null) throw new InvalidOperationException("当前平台没有可用的EtherCAT驱动。");
            return await action();
        }
        finally { Volatile.Write(ref operating, 0); }
    }
    public Task<SensorConfiguration> ReadAsync(int channel, Action authorize) => Exclusive(channel, authorize,
        () => hardware!.ReadConfigurationAsync(channel));

    public Task<object> SaveAsync(SensorWrite input, Action authorize) => Exclusive(input.Channel, authorize, async () =>
    {
        var sensitivity = Math.Round(input.Sensitivity, 4, MidpointRounding.AwayFromZero);
        var range = Validate(input, sensitivity);
        var writer = new ToolStore(storePath, authorize);
        writer.Initialize();
        var previous = writer.LoadSensors().SingleOrDefault(x => x.Channel == input.Channel);
        var sensor = (previous ?? new TorqueSensorProfile { Channel = input.Channel }).Copy();
        sensor.Name = $"CH{input.Channel}-{range:0.###} N·m";
        sensor.SerialNumber = input.Identifier.Trim();
        sensor.RangeMinimum = -range; sensor.RangeMaximum = range;
        sensor.RatedOutput = sensitivity; sensor.AccuracyPercent = input.Accuracy;
        sensor.FilterWindowSize = input.Filter;
        // Persist an uncertainty journal BEFORE touching hardware. A failed local
        // commit after a mode switch must never leave an old calibration usable.
        var before = await hardware!.ReadCalibrationInputAsync(input.Channel);
        if (!before.Valid) throw new InvalidOperationException("当前EtherCAT输入无效，未写入参数。");
        var journal = (previous ?? sensor).Copy();
        journal.InvalidateHardwareCalibration(uncertain: true);
        writer.SaveSensor(journal, previous);
        invalidateCapture?.Invoke(input.Channel);
        bool attempted = false;
        try
        {
            attempted = true;
            var result = await hardware!.WriteConfigurationAsync(input.Channel, new(sensitivity, range));
            if (!result.Succeeded)
            {
                if (!result.Uncertain && previous is not null) writer.SaveSensor(previous, journal);
                throw new InvalidOperationException(result.Error ?? "EtherCAT写入或回读失败，未保存新配置。");
            }
            var actual = await hardware.ReadCalibrationInputAsync(input.Channel);
            if (!actual.Valid || actual.Mode != 0 || (float)actual.Values.Sensitivity != (float)sensitivity || (float)actual.Values.Range != (float)range)
                throw new InvalidOperationException("EtherCAT结构解耦模式或参数回读不一致，通道需重新确认。");
            if (result.Changed || previous is null || previous.RequiresHardwareCalibration || previous.Identifier != sensor.Identifier ||
                previous.RatedOutput != sensor.RatedOutput || previous.RangeMaximum != sensor.RangeMaximum || previous.RangeMinimum != sensor.RangeMinimum)
                sensor.InvalidateHardwareCalibration();
            writer.SaveVerifiedChannelConfiguration(sensor, journal);
            attempted = false;
            try { refreshSensors(); } catch (Exception error) { Console.Error.WriteLine(error); }
            return (object)new { ok = true, channel = input.Channel, mode = 0, written = true, verified = true, requiresCalibration = sensor.RequiresHardwareCalibration };
        }
        catch
        {
            if (attempted) { try { refreshSensors(); } catch { } }
            throw;
        }
    });
    private static double Validate(SensorWrite input, double sensitivity)
    {
        var range = MeasurementInput.NewtonMetres(input.Range, input.Unit);
        if (input.Channel is < 0 or > 5 || !float.IsFinite((float)range) || (float)range <= 0 || !float.IsFinite((float)sensitivity) || (float)sensitivity <= 0 ||
            (input.Accuracy is double acc && (!double.IsFinite(acc) || acc < 0)) || input.Identifier is null || input.Identifier.Length > 128 || input.Filter is not (1 or 5 or 10 or 20 or 50))
            throw new ArgumentException("请检查通道、量程、灵敏度、精度和滤波设置。");
        return range;
    }
    public void SaveDraft(SensorWrite input, Action authorize)
    {
        authorize();
        var range = MeasurementInput.NewtonMetres(input.Range, input.Unit);
        if (range <= 0) throw new ArgumentException("传感器量程必须大于零。");
        if (isCapturing(input.Channel)) throw new InvalidOperationException("测试或标定正在进行，请停止后修改传感器配置。");
        if (input.Channel is < 0 or > 5 || !double.IsFinite(input.Range) || input.Range <= 0 || !double.IsFinite(input.Sensitivity) || input.Sensitivity <= 0 || (input.Accuracy is double acc && (!double.IsFinite(acc) || acc < 0)) || input.Identifier is null || input.Identifier.Length > 128 || input.Filter is not (1 or 5 or 10 or 20 or 50))
            throw new ArgumentException("请检查通道、量程、灵敏度、精度和滤波设置。");
        var writeStore = new ToolStore(storePath, authorize);
        writeStore.Initialize();
        var sensor = writeStore.LoadSensors().FirstOrDefault(x => x.Channel == input.Channel) ?? new TorqueSensorProfile { Channel = input.Channel };
        sensor.Name = $"CH{input.Channel}-{range:0.###} N·m";
        sensor.SerialNumber = input.Identifier.Trim();
        sensor.RangeMinimum = -range; sensor.RangeMaximum = range;
        sensor.RatedOutput = input.Sensitivity; sensor.AccuracyPercent = input.Accuracy;
        sensor.FilterWindowSize = input.Filter;
        // Software draft only: never imply hardware write/readback or calibration.
        sensor.InvalidateHardwareCalibration(uncertain: true);
        writeStore.SaveSensor(sensor);
        invalidateCapture?.Invoke(input.Channel);
        refreshSensors();
    }
    public void Delete(int channel, Action authorize)
    {
        authorize();
        if (channel is < 0 or > 5) throw new ArgumentException("通道无效。");
        if (Busy || isCapturing(channel)) throw new InvalidOperationException("测试或标定正在进行，请停止后修改传感器配置。");
        var writeStore = new ToolStore(storePath, authorize);
        writeStore.DeleteSensor(channel);
        invalidateCapture?.Invoke(channel);
        refreshSensors();
    }
}
