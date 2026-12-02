using Nl.Torque.Devices;
using System.Text.Json;
using Nl.Torque.Models;
using Nl.Torque.Sensors;
using Nl.Torque.Services;

public sealed record AlarmOptions(bool Enabled = true, string Port = "", int Baud = 115200, int DataBits = 8,
    string Parity = "None", string StopBits = "1", int Address = 1, int Channel = 1, bool Energize = true, int Seconds = 10);

public sealed class AlarmRuntime : IDisposable
{
    private readonly object gate = new();
    private readonly string path;
    private readonly ToolStore store;
    private readonly ISensorHardware? hardware;
    private readonly IAlarmOutput output;
    private AlarmOptions options = new();
    private TorqueSensorProfile[] sensors = [];
    private readonly bool[] latched = new bool[6];
    private bool active, busy;
    private string? error;
    private Timer? timer;
    private readonly Timer refreshTimer;
    public AlarmRuntime(string directory, ToolStore store, ISensorHardware? hardware, IAlarmOutput output)
    {
        path = Path.Combine(directory, "alarm-settings.json"); this.store = store; this.hardware = hardware; this.output = output;
        if (File.Exists(path)) { options = JsonSerializer.Deserialize<AlarmOptions>(File.ReadAllText(path)) ?? new(); Validate(options); }
        RefreshSensors();
        if (hardware is not null) hardware.SampleCaptured += Observe;
        refreshTimer = new Timer(_ => { try { RefreshSensors(); } catch (Exception ex) { lock(gate) { sensors = []; error = "无法读取传感器配置：" + ex.Message; } } }, null, 5000, 5000);
    }
    public void RefreshSensors() { store.Initialize(); var values = store.LoadSensors().Select(s => s.Copy()).ToArray(); lock(gate) sensors = values; }
    private static void Validate(AlarmOptions o)
    {
        if (o.Port is null || o.Port.Length > 512 || o.Baud is < 300 or > 4000000 || o.DataBits is < 5 or > 8 ||
            !Enum.TryParse<AlarmParity>(o.Parity, out _) || o.StopBits is not ("1" or "1.5" or "2") ||
            o.Address is < 1 or > 247 || o.Channel is < 1 or > 4 || o.Seconds is < 1 or > 86400)
            throw new ArgumentException("请检查报警灯串口参数、地址、通道和自动熄灭时间。");
    }
    public IReadOnlyList<string> AvailablePorts() => output.AvailablePorts();
    public object Status() { lock(gate) return new { options, active, busy, error }; }
    public void Save(AlarmOptions value)
    {
        Validate(value);
        lock(gate) {
            if (active || busy) throw new InvalidOperationException("请先确认报警灯已熄灭，再修改设置。");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.WriteAllText(temp, JsonSerializer.Serialize(value)); File.Move(temp, path, true); }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            options = value; error = null;
        }
    }
    private void Observe(SensorSample sample)
    {
        if (sample.State != 1 || sample.TimestampNs == 0 || sample.Channels.Length < 6) return;
        bool trigger = false;
        lock(gate) {
            if (!options.Enabled) return;
            foreach (var s in sensors) {
                var ch = s.Channel;
                if (ch is < 0 or > 5 || (sample.ReadyMask & (1u << ch)) == 0 || s.RequiresHardwareCalibration || !s.CalibrationDate.HasValue || !s.CalibrationValidUntil.HasValue || s.CalibrationValidUntil.Value.Date < BeijingClock.Today || !double.IsFinite(sample.Channels[ch])) continue;
                double value = s.Convert(sample.Channels[ch]);
                if (!double.IsFinite(value)) continue;
                bool outside = value < s.RangeMinimum || value > s.RangeMaximum;
                if (outside && !latched[ch]) trigger = true;
                latched[ch] = outside;
            }
            if (trigger && !active && !busy) { busy = true; _ = Task.Run(() => Execute(true, true)); }
        }
    }
    public void Set(bool on)
    {
        lock(gate) { if (busy) throw new InvalidOperationException("报警灯操作进行中。"); busy = true; }
        Execute(on, false);
    }
    private void Execute(bool on, bool background)
    {
        AlarmOptions o; lock(gate) o = options;
        try {
            if (string.IsNullOrWhiteSpace(o.Port)) throw new InvalidOperationException("请先选择串口并保存设置。");
            output.Set(new AlarmConnection(o.Port, o.Baud, o.DataBits, o.Parity, o.StopBits, o.Address, o.Channel, o.Energize), on);
            lock(gate) { active=on; error=null; timer?.Dispose(); timer=on ? new Timer(_ => AutoOff(),null,TimeSpan.FromSeconds(o.Seconds),Timeout.InfiniteTimeSpan) : null; }
        } catch(Exception ex) {
            lock(gate) { error=ex.Message; if(on) { active=true; timer?.Dispose(); timer=new Timer(_ => AutoOff(),null,TimeSpan.FromSeconds(o.Seconds),Timeout.InfiniteTimeSpan); } }
            if(!background) throw;
        } finally { lock(gate) busy=false; }
    }
    private void AutoOff() { lock(gate) { if(busy) { timer?.Change(1000,Timeout.Infinite); return; } busy=true; } Execute(false,true); }
    public void Dispose() { if(hardware is not null) hardware.SampleCaptured -= Observe; timer?.Dispose(); refreshTimer.Dispose(); }
}
