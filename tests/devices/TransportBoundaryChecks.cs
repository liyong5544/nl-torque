using Nl.Torque.Devices;
using Nl.Torque.Services;
using Nl.Torque.Sensors;
using Nl.Torque.Models;
using System.Text.Json;

internal static class TransportBoundaryChecks
{
    internal static void Run()
    {
        using var hardware = new ProbeHardware();
        using var live = new SensorLiveBuffer(hardware);
        foreach (var (time, value) in new[] { (1, 1d), (2, 100d), (3, 3d), (4, 5d) }) hardware.Emit(time, value);
        var sensor = new TorqueSensorProfile { Channel = 0, FilterWindowSize = 1, CalibrationDate = BeijingClock.Today,
            CalibrationValidUntil = BeijingClock.Today.AddDays(1) };
        var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        using (var data = JsonDocument.Parse(JsonSerializer.Serialize(live.Read(0, 0, true, 1, sensor, 0, [new(1, 2)]), json)))
        {
            var stats = data.RootElement.GetProperty("statistics").GetProperty("5");
            if (stats.GetProperty("maximum").GetDouble() != 5 || Math.Abs(stats.GetProperty("standardDeviation").GetDouble() - Math.Sqrt(8d / 3)) > 1e-10)
                throw new Exception("监视统计未排除暂停显示期间的样本");
            if (data.RootElement.GetProperty("points").GetArrayLength() != 4) throw new Exception("统计暂停范围不应修改设备采样流");
            if (data.RootElement.GetProperty("statistics").GetProperty("0.5").GetProperty("standardDeviation").GetDouble() != 0)
                throw new Exception("监视半秒窗口统计缺失");
        }
        using (var data = JsonDocument.Parse(JsonSerializer.Serialize(live.Read(0, 3, true, 1, sensor, 3), json)))
            if (data.RootElement.GetProperty("statistics").GetProperty("5").GetProperty("minimum").GetDouble() != 5)
                throw new Exception("清空显示后不得重复统计旧数据");
        Console.WriteLine("PASS: 监视窗口统计排除暂停及清空前样本，设备数据保持完整");
        var frame = ModbusRelayProtocol.CreateFrame(new("unused", 9600, 8, "None", "1", 1, 1, true), true);
        if (!frame.SequenceEqual(new byte[] { 1, 5, 0, 0, 255, 0, 140, 58 }))
            throw new Exception("Modbus 写线圈帧回归");
        Console.WriteLine("PASS: Modbus 固定帧");
    }

    private sealed class ProbeHardware : ISensorHardware
    {
        public event Action<SensorSample>? SampleCaptured;
        public void Emit(int seconds, double value) => SampleCaptured?.Invoke(new(1, 1, (ulong)seconds * 1_000_000_000, 0, [value, 0, 0, 0, 0, 0]));
        public Task<int> StartAsync(string path) => throw new NotSupportedException();
        public Task StopAsync() => throw new NotSupportedException();
        public Task<SensorConfiguration> ReadConfigurationAsync(int channel) => throw new NotSupportedException();
        public Task<ConfigurationResult> WriteConfigurationAsync(int channel, SensorConfiguration configuration) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
