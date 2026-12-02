using Nl.Torque.Acquisition;
using Nl.Torque.Licensing;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Nl.Torque.Services;
using Nl.Torque.Sensors;

// Device lifecycle is confined to the host; measurement/rule/storage remain in core.
public sealed class InspectionRuntime : IDisposable
{
    private readonly IAcquisitionAdapter acquisition;
    private readonly ToolStore store;
    private readonly InspectionAutomaticTest test;
    private readonly SemaphoreSlim commands = new(1, 1);
    private readonly Timer watchdog;
    private long lastReceived;
    private bool disposed;
    public InspectionRuntime(IAcquisitionAdapter acquisition, ToolStore store, string directory)
    {
        this.acquisition = acquisition; this.store = store;
        test = new(new InspectionResultStore(directory), Path.Combine(directory, "inspection-spool"),
            () => AcquisitionSnapshots.ForTest(acquisition.ReadStatus()), () => acquisition.AuthorizationError(LicenseFeatures.TorqueTest) is null && acquisition.ReadStatus().State == 1);
        acquisition.SampleReceived += Capture;
        watchdog = new Timer(_ => {
            if (!test.Running) return;
            if (acquisition.AuthorizationError(LicenseFeatures.TorqueTest) is { } denied) { test.Fail(denied); return; }
            if (acquisition.ReadStatus().State != 1 || Stopwatch.GetElapsedTime(Interlocked.Read(ref lastReceived)).TotalSeconds > 2)
                test.Fail("采集设备断开或超过 2 秒无新数据，点检已停止。");
        }, null, 500, 500);
    }
    public bool Available => acquisition.Hardware is not null;
    public InspectionRunStatus Status => test.ReadStatus(includeAttempts: false);
    public InspectionRunStatus ReadStatus(string? runId, int afterAttempt, bool includeAttempts) => test.ReadStatus(runId, afterAttempt, includeAttempts);
    private void Capture(AcquisitionSample sample)
    {
        if (acquisition.AuthorizationError(LicenseFeatures.TorqueTest) is { } denied) { test.Fail(denied); return; }
        Interlocked.Exchange(ref lastReceived, Stopwatch.GetTimestamp());
        try { test.OnSample(AcquisitionSnapshots.ForTest(sample)); }
        catch (Exception e) { test.Fail("点检采样处理失败：" + e.Message); }
    }
    public void SetJudgementUnit(bool useKgfCentimetres) => test.SetJudgementUnit(useKgfCentimetres);
    public async Task StartAsync(long id, Action<Action<bool>>? installSession = null)
    {
        await commands.WaitAsync();
        var startedHere = false;
        try
        {
            acquisition.RequireFeature(LicenseFeatures.TorqueTest);
            var status = test.ReadStatus(includeAttempts: false);
            if (status.Running || status.Phase is "saving" or "save-failed") throw new InvalidOperationException("请先停止当前点检或重试保存。");
            if (acquisition.Hardware is not { } hardware) throw new InvalidOperationException("当前平台没有兼容的EtherCAT适配器；请使用已验证的 Windows 采集主机或接入兼容驱动。");
            store.Initialize();
            var tool = store.LoadTools().SingleOrDefault(t => t.Id == id) ?? throw new ArgumentException("工具不存在。");
            var match = Regex.Match(tool.Sensor, @"^CH([0-5])$", RegexOptions.IgnoreCase);
            if (!match.Success) throw new ArgumentException("工具没有关联采集通道。");
            var sensor = store.LoadSensors().SingleOrDefault(s => s.Channel == int.Parse(match.Groups[1].Value)) ?? throw new ArgumentException("关联传感器未配置。");
            var channel = InspectionAutomaticTest.Validate(tool, sensor);
            if (!Nl.Torque.SignalProcessing.FirstPeakTorqueAlgorithm.IsValidSensitivity(tool.PeakSensitivity)) throw new ArgumentException("峰值灵敏度无效。");
            if (acquisition.ReadStatus().State == 3) throw new InvalidOperationException("当前处于 EtherCAT 诊断阶段，请先确认进入 OP 后再开始测量。");
            if (acquisition.ReadStatus().State != 1)
            {
                startedHere = true;
                var result = await acquisition.StartAcquisitionAsync();
                if (result != 0) throw new InvalidOperationException($"EtherCAT启动失败（{result}）。");
                if (acquisition.ReadStatus().State == 3)
                {
                    startedHere = false;
                    throw new InvalidOperationException("当前处于 EtherCAT 诊断阶段，请先确认进入 OP 后再开始测量。");
                }
            }
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(10))
            {
                var snapshot = acquisition.ReadStatus();
                if (snapshot.State == 1 && snapshot.TimestampNs != 0 && (snapshot.ReadyMask & (1u << channel)) != 0) break;
                await Task.Delay(50);
            }
            // Validate actual device coefficients before accepting any measurement.
            var actual = await hardware.ReadCalibrationInputAsync(channel);
            if (!actual.MatchesCalibration(sensor))
                throw new InvalidOperationException("EtherCAT参数与传感器档案不一致，请重新配置并标定。");
            acquisition.RequireFeature(LicenseFeatures.TorqueTest);
            Interlocked.Exchange(ref lastReceived, Stopwatch.GetTimestamp());
            if (installSession is null) test.Start(tool, sensor);
            else installSession(unit => test.Start(tool, sensor, useKgfCentimetres: unit));
        }
        catch
        {
            if (startedHere && acquisition.Hardware is { } hardware)
                try { await hardware.StopAsync(); } catch (Exception e) { Console.Error.WriteLine("采集启动回退失败：" + e.Message); }
            throw;
        }
        finally { commands.Release(); }
    }
    public void Stop() => test.Stop();
    public void RetrySave() => test.RetrySave(acquisition.AuthorizationError(LicenseFeatures.TorqueTest) is null);
    public void Dispose()
    {
        if (disposed) return; disposed = true;
        acquisition.SampleReceived -= Capture; watchdog.Dispose(); test.Dispose();
    }
}
