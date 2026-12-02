using System.Diagnostics;
using Nl.Torque.Acquisition;
using Nl.Torque.Licensing;
using System.Runtime.InteropServices;
using Nl.Torque.Models;
using Nl.Torque.Sensors;

namespace Nl.Torque.Services;

public sealed class AcquisitionService : IDisposable, IAsyncDisposable
{
    private Action<string>? requireLicense;
    public void ConfigureAuthorization(Action<string> require) => requireLicense = require;
    private readonly object _sync = new();
    private readonly Action<string, TaskCompletionSource<int>, CancellationToken>? _testWorker;
    private readonly Func<IEnumerable<TorqueSensorProfile>>? _loadSensors;
    private Func<IEnumerable<TorqueSensorProfile>>? startupProfiles;
    private Action<TorqueSensorProfile, TorqueSensorProfile>? saveStartupProfile;
    public void ConfigureStartupProfiles(Func<IEnumerable<TorqueSensorProfile>> load, Action<TorqueSensorProfile, TorqueSensorProfile> save)
    {
        lock (_sync)
        {
            if (_run is not null) throw new InvalidOperationException("连接开始后不能更换启动参数来源。");
            startupProfiles = load; saveStartupProfile = save;
        }
    }
    private void ConfigureStartupChannels(IntPtr context, CancellationToken cancellation)
    {
        var readChannels = new HashSet<int>();
        StartupSensorConfiguration.Replay(startupProfiles?.Invoke() ?? _loadSensors?.Invoke() ?? [], channel =>
        {
            cancellation.ThrowIfCancellationRequested();
            var code = NativeMethods.ReadCalibrationInput(context, (uint)channel, out var actual);
            if (code != 0) throw new InvalidOperationException($"启动读取CH{channel}失败（{code}），未进入OP。");
            Console.WriteLine("STARTUP_CONFIGURATION_READ " + System.Text.Json.JsonSerializer.Serialize(new {
                channel, phase = readChannels.Add(channel) ? "before-write" : "verified-read",
                mode = actual.Mode, sensitivity = float.IsFinite(actual.Sensitivity) ? (float?)actual.Sensitivity : null,
                range = actual.Range }));
            return new(new(actual.Sensitivity, actual.Range), (int)actual.Mode,
                [actual.M0, actual.M1, actual.M2, actual.M3, actual.M4, actual.M5]);
        }, (channel, expected) =>
        {
            cancellation.ThrowIfCancellationRequested();
            PublishStatus($"● PREOP：读取并写入CH{channel}结构模式0、灵敏度、量程");
            var code = NativeMethods.ConfigureFt6a(context, (uint)channel, (float)expected.Sensitivity, (float)expected.Range, out var result);
            var value = new Ft6ConfigurationWrite(code, result);
            if (value.Succeeded) lock (_sync) _unverifiedChannels &= ~(1u << channel);
            return new(value.Succeeded, value.Uncertain, result.Changed != 0,
                new(result.PreviousSensitivity, result.PreviousRange), new(result.Sensitivity, result.Range), value.Succeeded ? null : value.ErrorMessage);
        }, channel =>
        {
            cancellation.ThrowIfCancellationRequested();
            PublishStatus($"● PREOP：将CH{channel}切换为结构解耦");
            var code = NativeMethods.SetFt6aStructural(context, (uint)channel);
            if (code != 0) throw new InvalidOperationException($"CH{channel}结构解耦写入或回读失败（{code}），未进入OP。");
            lock (_sync) _unverifiedChannels &= ~(1u << channel);
        }, (previous, updated) =>
        {
            if (saveStartupProfile is null) throw new InvalidOperationException("启动参数变化，但未配置安全保存回调。");
            saveStartupProfile(previous, updated);
        });
    }
    private AcquisitionRun? _run;
    private NativeSnapshot _lastSnapshot;
    private EcatDiagnostics? _diagnostics;
    private volatile bool _checking;
    public bool IsChecking => _checking;
    public EcatDiagnostics? Diagnostics { get { lock (_sync) return _diagnostics; } }
    private sealed record DiagnosticCommand(int Action)
    {
        internal readonly TaskCompletionSource<int> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    public Task RefreshDiagnosticsAsync() => QueueDiagnosticCommand(0);
    public Task EnterOperationalAsync() => QueueDiagnosticCommand(1);
    public Task RequestPreOpAsync() => QueueDiagnosticCommand(2);
    private async Task QueueDiagnosticCommand(int action)
    {
        DiagnosticCommand command;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_run is not { StopRequested: false, Loop.IsCompleted: false } run || _lastSnapshot.State != 3)
                throw new InvalidOperationException("请先连接并进入诊断阶段。");
            if (run.Configuration is not null || run.Diagnostic is not null)
                throw new InvalidOperationException("正在读取或配置设备，请稍后再试。");
            command = new(action); run.Diagnostic = command;
        }
        var result = await command.Completion.Task;
        if (result != 0) throw new InvalidOperationException($"EtherCAT 操作失败（{result}），连接已保留，请刷新诊断查看从站状态。");
    }
    private void RefreshDiagnostics(IntPtr context)
    {
        var result = NativeMethods.GetDiagnostics(context, out var d);
        if (result != 0)
        {
            lock (_sync) _diagnostics = new(DateTimeOffset.UtcNow,result,result,null,
                [new(0,result,null,result,null)],
                Enumerable.Range(0,6).Select(i => new EcatChannelDiagnostic(i,result,0,null,null,null)).ToArray());
            return;
        }
        EcatSlaveDiagnostic Slave(int i, NativeSlaveDiagnostic v) => new(i,v.StateResult,v.StateResult == 0 ? (int)v.State : null,v.AlResult,v.AlResult == 0 ? (int)v.AlCode : null);
        EcatChannelDiagnostic Channel(int i, NativeChannelDiagnostic v) => new(i,v.Result,v.VendorError,v.Result is 0 or -7 ? (int)v.Mode : null,
            (v.Result is 0 or -7) && float.IsFinite(v.Sensitivity) ? v.Sensitivity : null,
            (v.Result is 0 or -7) && float.IsFinite(v.Range) ? v.Range : null);
        var value = new EcatDiagnostics(DateTimeOffset.UtcNow,result,d.MasterResult,
            result == 0 && d.MasterResult == 0 ? (int)d.MasterState : null,
            d.S0.StateResult == -8 ? [Slave(0,d.S1)] : [Slave(0,d.S0),Slave(1,d.S1)],
            [Channel(0,d.C0),Channel(1,d.C1),Channel(2,d.C2),Channel(3,d.C3),Channel(4,d.C4),Channel(5,d.C5)]);
        lock (_sync) _diagnostics = value;
    }
    private bool _disposed;
    private uint _unverifiedChannels;
    // Held by the settings page through the hardware write AND local commit.
    private bool _configurationSaveInProgress;
    internal bool ConfigurationSaveInProgress
    {
        get { lock (_sync) return _configurationSaveInProgress; }
        set { lock (_sync) _configurationSaveInProgress = value; }
    }

    private bool CanEnterStructuralOp() =>
        Diagnostics is { CanEnterOp: true } diagnostics && diagnostics.Channels.All(channel => channel.Mode == 0);

    private sealed class AcquisitionRun
    {
        internal readonly CancellationTokenSource Cancellation = new();
        internal TaskCompletionSource<int> Opened = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Loop = Task.CompletedTask;
        internal bool StopRequested;
        internal DiagnosticCommand? Diagnostic;
        internal Ft6ConfigurationRequest? Configuration;
    }

    public Task<CalibrationInputConfiguration> ReadCalibrationInputAsync(int channel)
    {
        if (channel is < 0 or > 5) throw new ArgumentOutOfRangeException(nameof(channel));
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_run is not { StopRequested: false, Loop.IsCompleted: false } run || _lastSnapshot.State is not (1 or 3))
                throw new InvalidOperationException("请先连接 EtherCAT，等待EtherCAT在线。");
            if (run.Configuration is not null || run.Diagnostic is not null)
                throw new InvalidOperationException("正在读取或配置设备，请稍后再试。");
            var request = new Ft6ConfigurationRequest((uint)channel, 0, 0, true)
            { CalibrationCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            run.Configuration = request;
            return request.CalibrationCompletion.Task;
        }
    }

    private sealed record Ft6ConfigurationRequest(uint Channel, float Sensitivity, float Range, bool ReadOnly)
    {
        internal TaskCompletionSource<CalibrationInputConfiguration>? CalibrationCompletion;
        internal TaskCompletionSource<EepromSaveResult>? EepromCompletion;
        internal readonly TaskCompletionSource<Ft6ConfigurationWrite> Completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public Task<EepromSaveResult> SaveEepromAsync()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_run is not { StopRequested: false, Loop.IsCompleted: false } run || _lastSnapshot.State is not (1 or 3))
                throw new InvalidOperationException("请先连接EtherCAT。");
            if (run.Configuration is not null || run.Diagnostic is not null)
                throw new InvalidOperationException("设备正在读写，请稍后再试。");
            var request = new Ft6ConfigurationRequest(0, 0, 0, true) { EepromCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            run.Configuration = request;
            return request.EepromCompletion.Task;
        }
    }

    public Task<Ft6ConfigurationWrite> ConfigureFt6aAsync(int channel, double sensitivity, double range)
    {
        if (channel is < 0 or > 5 || !float.IsFinite((float)sensitivity) || sensitivity <= 0 ||
            (float)sensitivity <= 0 || !float.IsFinite((float)range) || range <= 0 || (float)range <= 0)
            throw new ArgumentException("通道必须为 CH0～CH5，灵敏度和量程必须为可用的正数。");
        return QueueConfiguration(channel, (float)sensitivity, (float)range, readOnly: false);
    }

    public async Task<NativeFt6ConfigResult> ReadFt6aAsync(int channel)
    {
        var read = await QueueConfiguration(channel, 0, 0, readOnly: true);
        if (read.Status == -11)
            throw new InvalidOperationException("EtherCAT当前为矩阵解耦模式，不能作为独立扭矩传感器参数回填。");
        if (!read.Succeeded || read.Result.ReadbackValid == 0 ||
            !float.IsFinite(read.Result.Sensitivity) || read.Result.Sensitivity <= 0 ||
            !float.IsFinite(read.Result.Range) || read.Result.Range <= 0)
            throw new InvalidOperationException($"读取EtherCAT失败（驱动 {read.Status}，EtherCAT {read.Result.VendorError} / 0x{read.Result.VendorError:X}），输入框保持不变。");
        return read.Result;
    }

    private Task<Ft6ConfigurationWrite> QueueConfiguration(int channel, float sensitivity, float range, bool readOnly)
    {
        if (channel is < 0 or > 5) throw new ArgumentOutOfRangeException(nameof(channel));
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_run is not { StopRequested: false, Loop.IsCompleted: false } run || _lastSnapshot.State is not (1 or 3))
                throw new InvalidOperationException("请先连接 EtherCAT，等待EtherCAT在线后再读写参数。");
            if (run.Configuration is not null || run.Diagnostic is not null)
                throw new InvalidOperationException("正在读写EtherCAT，请等待本次操作完成。");
            var request = new Ft6ConfigurationRequest((uint)channel, sensitivity, range, readOnly);
            run.Configuration = request;
            return request.Completion.Task;
        }
    }

    internal void BlockUnverifiedChannel(int channel)
    {
        lock (_sync) _unverifiedChannels |= 1u << channel;
    }

    private bool ProcessConfiguration(IntPtr context, AcquisitionRun run)
    {
        Ft6ConfigurationRequest? request;
        lock (_sync) request = run.StopRequested ? null : run.Configuration;
        if (request is null) return false;
        if (request.EepromCompletion is { } eeprom)
        {
            try
            {
                var paused = LastSnapshot; paused.State = 3; paused.TimestampNs = 0;
                paused.Ft6AReadyMask = paused.Enc4AReadyMask = 0;
                LastSnapshot = paused;
                PublishStatus("● EEPROM 整卡保存：暂停采样 / PREOP");
                requireLicense?.Invoke(LicenseFeatures.Calibration);
                var code = NativeMethods.SaveEeprom(context, out var native);
                NativeMethods.GetSnapshot(context, out var current);
                LastSnapshot = current;
                RefreshDiagnostics(context);
                bool? saved = native.Saved != 0 ? true : native.Attempted != 0 ? null : false;
                var message = code != 0 ? $"EEPROM 操作未全部确认（驱动 {code} / EtherCAT {native.VendorError}）；请勿自动重试。" :
                    native.ResumeStatus != 0 ? $"EEPROM 已确认保存，但恢复 OP 失败（{native.ResumeStatus}），请手动重新连接。" : null;
                eeprom.TrySetResult(new(saved, native.Attempted != 0, current.State == 1,
                    native.CounterBefore <= ushort.MaxValue ? native.CounterBefore : null,
                    native.CounterAfter <= ushort.MaxValue ? native.CounterAfter : null, message));
                PublishStatus(message is null ? "● EEPROM 保存已确认，等待 PDO 数据" : "● " + message);
            }
            catch (EntryPointNotFoundException)
            { eeprom.TrySetException(new InvalidOperationException("采集 DLL 缺少 EEPROM 接口，请更新完整运行包。")); }
            catch (Exception error) { eeprom.TrySetException(error); }
            finally
            {
                NativeMethods.GetSnapshot(context, out var current); LastSnapshot = current;
                lock (_sync) run.Configuration = null;
            }
            return true;
        }
        if (request.CalibrationCompletion is { } completion)
        {
            CalibrationInputConfiguration? input = null;
            Exception? error = null;
            try
            {
                requireLicense?.Invoke(LicenseFeatures.Acquisition);
                var status = NativeMethods.ReadCalibrationInput(context, request.Channel, out var actual);
                if (status != 0) throw new InvalidOperationException($"读取标定输入失败（驱动 {status} / EtherCAT {actual.VendorError}），未写入参数。");
                input = new(new(actual.Sensitivity, actual.Range), (int)actual.Mode,
                    [actual.M0, actual.M1, actual.M2, actual.M3, actual.M4, actual.M5]);
                if (!input.Valid) throw new InvalidOperationException("EtherCAT当前输入参数无效，标定未启用。");
            }
            catch (Exception exception) { error = exception; }
            lock (_sync) run.Configuration = null;
            if (error is not null) completion.TrySetException(error);
            else completion.TrySetResult(input!);
            return true;
        }
        Ft6ConfigurationWrite write = default;
        Exception? failure = null;
        try
        {
            NativeFt6ConfigResult result;
            requireLicense?.Invoke(request.ReadOnly ? LicenseFeatures.Acquisition : LicenseFeatures.Calibration);
            var status = request.ReadOnly
                ? NativeMethods.ReadFt6a(context, request.Channel, out result)
                : NativeMethods.ConfigureFt6a(context, request.Channel,
                    request.Sensitivity, request.Range, out result);
            write = new(status, result);
            lock (_sync)
            {
                if (status == 0 && !request.ReadOnly) _unverifiedChannels &= ~(1u << (int)request.Channel);
                else if (write.Uncertain) _unverifiedChannels |= 1u << (int)request.Channel;
            }
        }
        catch (EntryPointNotFoundException)
        {
            failure = new InvalidOperationException(
                "采集 DLL 版本不匹配，请同时更新 NL.Torque 和 nl_acquisition.dll。");
        }
        catch (Exception exception) { failure = exception; }
        // Release the slot before waking a caller that may need to roll back.
        lock (_sync) run.Configuration = null;
        if (failure is not null) request.Completion.TrySetException(failure);
        else request.Completion.TrySetResult(write);
        return true;
    }

    private void FailPendingConfiguration(AcquisitionRun run)
    {
        lock (_sync)
        {
            run.Configuration?.Completion.TrySetException(new InvalidOperationException(
                "连接已中断或停止，本次读写未执行。重新连接后请再次操作。"));
            run.Configuration?.CalibrationCompletion?.TrySetException(new InvalidOperationException("连接已中断，本次标定输入读取未完成。"));
            run.Configuration?.EepromCompletion?.TrySetException(new InvalidOperationException("连接已中断，EEPROM 保存结果未确认，请勿自动重试。"));
            run.Configuration = null;
            run.Diagnostic?.Completion.TrySetException(new InvalidOperationException("连接已停止。"));
            run.Diagnostic = null;
        }
    }

    public AcquisitionService(Func<IEnumerable<TorqueSensorProfile>>? loadSensors = null) =>
        _loadSensors = loadSensors;

    private AcquisitionService(
        Action<string, TaskCompletionSource<int>, CancellationToken> testWorker) =>
        _testWorker = testWorker;

    // NativeSnapshot is larger than an atomic machine word. Publish and read
    // whole snapshots under the same lock to avoid torn UI/session reads.
    public NativeSnapshot LastSnapshot
    {
        get
        {
            lock (_sync)
            {
                var snapshot = _lastSnapshot;
                snapshot.Ft6AReadyMask &= ~_unverifiedChannels;
                return snapshot;
            }
        }
        private set { lock (_sync) _lastSnapshot = value; }
    }
    public bool IsRunning
    {
        get
        {
            lock (_sync)
                return !ConfigurationSaveInProgress &&
                       _run is { StopRequested: false, Loop.IsCompleted: false, Configuration: null } &&
                       _lastSnapshot.State == 1;
        }
    }
    public double CurrentSampleRateHz
    {
        get
        {
            var cycle = LastSnapshot.MainCycleUs;
            return cycle == 0 ? 0 : 1_000_000d / cycle;
        }
    }

    public bool IsConnecting
    {
        get
        {
            lock (_sync)
                return _run is { StopRequested: false, Loop.IsCompleted: false } &&
                       _lastSnapshot.State != 1;
        }
    }

    /// <summary>
    /// Raised synchronously on the acquisition worker for every new FT6A PDO.
    /// Subscribers must return quickly; samples are not buffered.
    /// </summary>
    public event EventHandler<NativeSnapshot>? SampleCaptured;
    public event EventHandler<NativeSnapshot>? SnapshotChanged;
    public event EventHandler<string>? StatusChanged;

    public async Task<int> StartAsync(string eniPath)
    {
        while (true)
        {
            Task? stopping = null;
            Task<int>? opening = null;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_run is { Loop.IsCompleted: false } current)
                {
                    if (current.StopRequested) stopping = current.Loop;
                    else opening = current.Opened.Task;
                }
                else
                {
                    var run = new AcquisitionRun();
                    _run = run;
                    _lastSnapshot = default;
                    _diagnostics = null;
                    run.Loop = Task.Run(() => ExecuteRun(eniPath, run));
                    opening = run.Opened.Task;
                }
            }
            // Never start a second native context while the previous one is
            // closing. Concurrent starts share the real open result.
            if (opening is not null) return await opening.ConfigureAwait(false);
            await stopping!.ConfigureAwait(false);
        }
    }

    public async Task StopAsync()
    {
        Task loop;
        lock (_sync) loop = RequestStopLocked();
        await loop.ConfigureAwait(false);
    }

    private Task RequestStopLocked()
    {
        if (_run is not { Loop.IsCompleted: false } run) return Task.CompletedTask;
        if (!run.StopRequested)
        {
            run.StopRequested = true;
            run.Cancellation.Cancel();
        }
        return run.Loop;
    }

    private void ExecuteRun(string eniPath, AcquisitionRun run)
    {
        try
        {
            if (_testWorker is { } worker)
                worker(eniPath, run.Opened, run.Cancellation.Token);
            else
                Run(eniPath, run, run.Cancellation.Token);
        }
        catch (OperationCanceledException) when (run.Cancellation.IsCancellationRequested)
        {
            run.Opened.TrySetResult(-1003);
        }
        catch (Exception exception)
        {
            run.Opened.TrySetResult(-1002);
            MarkNotRunning();
            PublishStatus($"● 采集异常：{exception.Message}");
        }
        finally
        {
            FailPendingConfiguration(run);
            NativeSnapshot stopped;
            bool requested;
            lock (_sync)
            {
                requested = run.StopRequested;
                _diagnostics = null;
                _lastSnapshot.State = 0;
                _lastSnapshot.MainCycleUs = 0;
                _lastSnapshot.Enc4AReadyMask = 0;
                _lastSnapshot.Ft6AReadyMask = 0;
                stopped = _lastSnapshot;
                // No later Stop may cancel this source once it is disposed.
                run.StopRequested = true;
                run.Cancellation.Dispose();
            }
            run.Opened.TrySetResult(requested ? -1003 : -1002);
            try { SnapshotChanged?.Invoke(this, stopped); }
            catch (Exception exception) { Debug.WriteLine(exception); }
            if (requested) PublishStatus("○ EtherCAT 未连接");
        }
    }

    private void PublishStatus(string status)
    {
        // A status subscriber must not prevent the worker from releasing its
        // native context or completing callers waiting for startup/shutdown.
        var handlers = StatusChanged;
        if (handlers is null) return;
        foreach (EventHandler<string> handler in handlers.GetInvocationList())
        {
            try { handler(this, status); }
            catch (Exception exception) { Debug.WriteLine(exception); }
        }
    }

    private void MarkNotRunning()
    {
        lock (_sync) _lastSnapshot.State = 0;
    }

    // Retry only power/link/state failures. Invalid ENI, layout, ownership,
    // unsupported SDK and unknown errors require operator intervention.
    internal static bool IsRetryable(int result, int vendorError) =>
        result is -5 or -9 or -10 || result == -2 && vendorError is
            32776 or 32781 or 32784 or 32785 or 32787 or 32788 or
            32792 or 32794 or 32795 or 32812 or 32813 or 32814 or
            32817 or 32826 or 32829 or 32835 or 32840 or
            34817 or 34818 or 80003 or 80004 or 80011 or 80014 or 80015;

    internal static uint FillStartupConfiguration(IEnumerable<TorqueSensorProfile> sensors,
        Span<float> sensitivity, Span<float> range)
    {
        uint mask = 0;
        foreach (var sensor in sensors)
        {
            // Legacy profiles with no nameplate sensitivity are not configured.
            if (sensor.RatedOutput == 0) continue;
            var output = (float)sensor.RatedOutput;
            var fullScale = (float)Math.Max(Math.Abs(sensor.RangeMinimum), Math.Abs(sensor.RangeMaximum));
            if (sensor.Channel is < 0 or > 5 || !float.IsFinite(output) || output <= 0 ||
                !float.IsFinite(fullScale) || fullScale <= 0)
                throw new InvalidOperationException($"CH{sensor.Channel} 已保存的灵敏度或量程无效，初始化已停止。");
            sensitivity[sensor.Channel] = output;
            range[sensor.Channel] = fullScale;
            mask |= 1u << sensor.Channel;
        }
        return mask;
    }

    private unsafe int OpenWithSavedConfiguration(IntPtr context, string eniPath)
    {
        Span<float> sensitivity = stackalloc float[6];
        Span<float> range = stackalloc float[6];
        // Reload on every connection attempt so recovery uses the latest save.
        var mask = FillStartupConfiguration(_loadSensors?.Invoke() ?? [], sensitivity, range);
        if (mask == 0) return NativeMethods.Open(context, 0, 0, eniPath);
        PublishStatus("● EtherCAT 初始化：写入并回读已保存通道的灵敏度、量程");
        int result;
        fixed (float* sensitivities = sensitivity, ranges = range)
            result = NativeMethods.OpenConfigured(context, 0, 0, eniPath, mask, sensitivities, ranges);
        if (result == 0)
            lock (_sync) _unverifiedChannels &= ~mask;
        return result;
    }

    private void Run(string eniPath, AcquisitionRun run,
                     CancellationToken cancellation)
    {
        try
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                // A failed connection may race the UI's local save/rollback.
                // Wait for that commit before selecting the parameters to replay.
                while (ConfigurationSaveInProgress)
                    if (cancellation.WaitHandle.WaitOne(50)) cancellation.ThrowIfCancellationRequested();
                _checking = true;
                PublishStatus("● EtherCAT 连接中：加载 ENI / 检查 PREOP 和实际参数");
                var context = NativeMethods.Create();
                if (context == IntPtr.Zero)
                {
                    _checking = false;
                    run.Opened.TrySetResult(-1);
                    PublishStatus("● 无法创建采集会话");
                    return;
                }
                int result;
                NativeSnapshot snapshot;
                try
                {
                    requireLicense?.Invoke(LicenseFeatures.Acquisition);
                    result = NativeMethods.Prepare(context, 0, 0, eniPath);
                    NativeMethods.GetSnapshot(context, out snapshot);
                    cancellation.ThrowIfCancellationRequested();
                    if (snapshot.State == 3)
                    {
                        var startupVerified = false;
                        string? startupError = null;
                        LastSnapshot = snapshot;
                        RefreshDiagnostics(context);
                        if (Diagnostics?.CanEnterOp == true)
                        {
                            try
                            {
                                ConfigureStartupChannels(context, cancellation);
                                RefreshDiagnostics(context);
                                if (!CanEnterStructuralOp())
                                    throw new InvalidOperationException("六通道结构解耦未全部通过回读确认。");
                                startupVerified = true;
                            }
                            catch (InvalidOperationException error)
                            {
                                startupError = error.Message;
                                result = -9;
                                RefreshDiagnostics(context);
                            }
                            if (startupVerified)
                            {
                                cancellation.ThrowIfCancellationRequested();
                                PublishStatus("● EtherCAT 检查通过，自动进入 OP 并启动采集");
                                requireLicense?.Invoke(LicenseFeatures.Acquisition);
                                result = NativeMethods.EnterOp(context);
                                RefreshDiagnostics(context);
                                NativeMethods.GetSnapshot(context, out snapshot);
                                LastSnapshot = snapshot;
                            }
                        }
                        _checking = false;
                        if (snapshot.State != 1)
                        {
                            run.Opened.TrySetResult(result != 0 ? result : -9);
                            PublishStatus(startupError is null
                                ? $"● EtherCAT 检查或连接未通过（驱动 {snapshot.DriverError} / EtherCAT {snapshot.VendorError}），请查看诊断并点击重新连接。"
                                : $"● {startupError}请检查参数后点击重新连接。");
                        }
                        while (snapshot.State != 1 && !cancellation.IsCancellationRequested)
                        {
                            if (ProcessConfiguration(context, run)) RefreshDiagnostics(context);
                            DiagnosticCommand? command;
                            lock (_sync) command = run.StopRequested ? null : run.Diagnostic;
                            if (command is not null)
                            {
                                try
                                {
                                    if (command.Action == 1)
                                    {
                                        requireLicense?.Invoke(LicenseFeatures.Acquisition);
                                        RefreshDiagnostics(context);
                                        if (!startupVerified || !CanEnterStructuralOp())
                                            throw new InvalidOperationException("结构解耦启动检查未通过，请先重新连接。");
                                    }
                                    var status = command.Action == 1 ? NativeMethods.EnterOp(context) : command.Action == 2 ? NativeMethods.RequestPreOp(context) : 0;
                                    RefreshDiagnostics(context);
                                    NativeMethods.GetSnapshot(context, out snapshot);
                                    LastSnapshot = snapshot;
                                    command.Completion.TrySetResult(status);
                                }
                                catch (Exception error) { command.Completion.TrySetException(error); }
                                finally { lock (_sync) run.Diagnostic = null; }
                            }
                            if (snapshot.State == 1) break;
                            cancellation.WaitHandle.WaitOne(50);
                        }
                        cancellation.ThrowIfCancellationRequested();
                        result = 0;
                    }
                    var refresh = Stopwatch.StartNew();
                    ulong lastSampleTimestampNs = 0;
                    var receiving = false;
                    while (result == 0)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        result = NativeMethods.Poll(context, 100);
                        NativeMethods.GetSnapshot(context, out snapshot);
                        cancellation.ThrowIfCancellationRequested();
                        if (result != 0) break;
                        // The queue and SDO APIs are not thread-safe. Only this
                        // worker touches the context, including across recovery.
                        if (ProcessConfiguration(context, run))
                            NativeMethods.GetSnapshot(context, out snapshot);
                        var newSample = snapshot.TimestampNs != 0 &&
                                        snapshot.TimestampNs != lastSampleTimestampNs;
                        // Native Open verifies OP; wait for actual data before
                        // making the device available to a measurement.
                        if (!receiving && !newSample) continue;
                        LastSnapshot = snapshot;
                        snapshot = LastSnapshot;
                        if (!receiving)
                        {
                            receiving = true;
                            run.Opened.TrySetResult(0);
                            PublishStatus("● EtherCAT OP / PDO 正常");
                            SnapshotChanged?.Invoke(this, snapshot);
                        }
                        if (newSample)
                        {
                            lastSampleTimestampNs = snapshot.TimestampNs;
                            SampleCaptured?.Invoke(this, snapshot);
                        }
                        if (refresh.ElapsedMilliseconds >= 33)
                        {
                            SnapshotChanged?.Invoke(this, snapshot);
                            refresh.Restart();
                        }
                    }
                    snapshot.State = 0;
                    snapshot.MainCycleUs = snapshot.Enc4AReadyMask = snapshot.Ft6AReadyMask = 0;
                    lock (_sync)
                    {
                        _lastSnapshot = snapshot;
                        // A caller arriving during recovery waits for the new
                        // connection, not the previous successful open.
                        if (run.Opened.Task.IsCompletedSuccessfully && run.Opened.Task.Result == 0)
                            run.Opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                    // Notify loss immediately, even inside the 33 ms UI throttle.
                    SnapshotChanged?.Invoke(this, snapshot);
                }
                finally
                {
                    _checking = false;
                    FailPendingConfiguration(run);
                    try { NativeMethods.Close(context); }
                    finally { NativeMethods.Destroy(context); }
                }
                run.Opened.TrySetResult(result);
                PublishStatus($"● EtherCAT 采集已停止（驱动 {result} / EtherCAT {snapshot.VendorError}），请查看诊断并点击重新连接。");
                return;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            run.Opened.TrySetResult(-1003);
        }
        catch (DllNotFoundException)
        {
            _checking = false;
            run.Opened.TrySetResult(-1000);
            MarkNotRunning();
            PublishStatus("● 缺少 nl_acquisition.dll 或 pci_zecm.dll");
        }
        catch (BadImageFormatException)
        {
            _checking = false;
            run.Opened.TrySetResult(-1001);
            MarkNotRunning();
            PublishStatus("● 采集 DLL 不是 x64 版本");
        }
        catch (EntryPointNotFoundException)
        {
            _checking = false;
            run.Opened.TrySetResult(-1002);
            MarkNotRunning();
            PublishStatus("● 采集 DLL 版本不匹配，请同时更新程序和 nl_acquisition.dll");
        }
        catch (Exception exception)
        {
            _checking = false;
            run.Opened.TrySetResult(-1002);
            MarkNotRunning();
            PublishStatus($"● 采集异常：{exception.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task loop;
        lock (_sync)
        {
            _disposed = true;
            loop = RequestStopLocked();
        }
        await loop.ConfigureAwait(false);
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public static bool LifecycleSelfTest() =>
        LifecycleSelfTestAsync().GetAwaiter().GetResult();

    private static async Task<bool> LifecycleSelfTestAsync()
    {
        var timeout = TimeSpan.FromSeconds(5);
        using var opening = new ManualResetEventSlim();
        using var releaseOpen = new ManualResetEventSlim();
        var starts = 0;
        using (var failing = new AcquisitionService((_, opened, cancellation) =>
        {
            Interlocked.Increment(ref starts);
            opening.Set();
            releaseOpen.Wait(cancellation);
            opened.TrySetResult(-7);
        }))
        {
            var first = failing.StartAsync("self-test");
            if (!opening.Wait(timeout)) return false;
            var second = failing.StartAsync("self-test");
            releaseOpen.Set();
            var results = await Task.WhenAll(first, second).WaitAsync(timeout)
                .ConfigureAwait(false);
            await failing.StopAsync().WaitAsync(timeout).ConfigureAwait(false);
            if (starts != 1 || results.Any(result => result != -7) || failing.IsRunning)
                return false;
            try { _ = failing._run!.Cancellation.Token; return false; }
            catch (ObjectDisposedException) { }
        }

        using var pendingOpen = new ManualResetEventSlim();
        using (var cancelled = new AcquisitionService((_, _, cancellation) =>
        {
            pendingOpen.Set();
            cancellation.WaitHandle.WaitOne();
            cancellation.ThrowIfCancellationRequested();
        }))
        {
            var starting = cancelled.StartAsync("self-test");
            if (!pendingOpen.Wait(timeout)) return false;
            await cancelled.StopAsync().WaitAsync(timeout).ConfigureAwait(false);
            if (await starting.WaitAsync(timeout).ConfigureAwait(false) != -1003 ||
                cancelled.IsRunning) return false;
        }

        using var firstClosing = new ManualResetEventSlim();
        using var releaseClose = new ManualResetEventSlim();
        AcquisitionService? service = null;
        var active = 0;
        var overlap = 0;
        var runNumber = 0;
        service = new AcquisitionService((_, opened, cancellation) =>
        {
            if (Interlocked.Increment(ref active) != 1) Interlocked.Exchange(ref overlap, 1);
            var number = Interlocked.Increment(ref runNumber);
            try
            {
                service!.LastSnapshot = new NativeSnapshot { State = 1, MainCycleUs = 1000 };
                opened.TrySetResult(0);
                if (number == 3) throw new InvalidOperationException("self-test worker failure");
                cancellation.WaitHandle.WaitOne();
                if (number == 1)
                {
                    firstClosing.Set();
                    if (!releaseClose.Wait(timeout)) throw new TimeoutException("self-test close gate");
                }
            }
            finally { Interlocked.Decrement(ref active); }
        });
        try
        {
            if (await service.StartAsync("self-test").WaitAsync(timeout).ConfigureAwait(false) != 0 ||
                !service.IsRunning) return false;
            var stopping = service.StopAsync();
            if (!firstClosing.Wait(timeout)) return false;
            var restarting = service.StartAsync("self-test");
            if (restarting.IsCompleted) return false;
            releaseClose.Set();
            await stopping.WaitAsync(timeout).ConfigureAwait(false);
            if (await restarting.WaitAsync(timeout).ConfigureAwait(false) != 0 ||
                !service.IsRunning || overlap != 0) return false;
            await service.StopAsync().WaitAsync(timeout).ConfigureAwait(false);
            await service.StartAsync("self-test").WaitAsync(timeout).ConfigureAwait(false);
            await service._run!.Loop.WaitAsync(timeout).ConfigureAwait(false);
            if (service.IsRunning || service.LastSnapshot.State != 0 || active != 0) return false;
            await service.DisposeAsync().ConfigureAwait(false);
            try { await service.StartAsync("self-test").ConfigureAwait(false); return false; }
            catch (ObjectDisposedException) { }
            return runNumber == 3 && overlap == 0;
        }
        finally
        {
            releaseClose.Set();
            await service.DisposeAsync().ConfigureAwait(false);
        }
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct NativeSlaveDiagnostic { public int StateResult, AlResult; public uint State, AlCode; }
[StructLayout(LayoutKind.Sequential)]
public struct NativeChannelDiagnostic { public int Result, VendorError; public uint Mode; public float Sensitivity, Range; }
[StructLayout(LayoutKind.Sequential)]
public struct NativeEcatDiagnostics
{
    public int MasterResult; public uint MasterState;
    public NativeSlaveDiagnostic S0, S1;
    public NativeChannelDiagnostic C0, C1, C2, C3, C4, C5;
}

[StructLayout(LayoutKind.Sequential)]
public struct NativeSnapshot
{
    public int State;
    public int DriverError;
    public int VendorError;
    public uint MainCycleUs;
    public uint Enc4AReadyMask;
    public uint Ft6AReadyMask;
    public ulong TimestampNs;
    public ulong Ft6ASampleCount;
    public ulong Ft6ADroppedSamples;
    public uint Ft6ACycleCounter;
    public double Fx;
    public double Fy;
    public double Fz;
    public double Tx;
    public double Ty;
    public double Tz;

    public double Channel(int index) => index switch
    {
        0 => Fx, 1 => Fy, 2 => Fz, 3 => Tx, 4 => Ty, 5 => Tz,
        _ => 0
    };
}

[StructLayout(LayoutKind.Sequential)]
public struct NativeFt6ConfigResult
{
    public int VendorError, RollbackStatus, RollbackVendorError;
    public uint WriteAttempted, Changed, ReadbackValid;
    public float Sensitivity, Range, PreviousSensitivity, PreviousRange;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeEepromResult
{
    public uint Attempted, Saved, CounterBefore, CounterAfter, LoadFactoryDefault, SaveError, InitializationError;
    public int VendorError, ResumeStatus;
}

[StructLayout(LayoutKind.Sequential)]
public struct NativeCalibrationInput
{
    public uint Mode;
    public float Sensitivity, Range, M0, M1, M2, M3, M4, M5;
    public int VendorError;
}

public readonly record struct Ft6ConfigurationWrite(int Status, NativeFt6ConfigResult Result)
{
    public bool Succeeded => Status == 0;
    public bool Uncertain => !Succeeded && Result.WriteAttempted != 0 && Result.RollbackStatus != 0;
    public string ErrorMessage => Status == -11
        ? "EtherCAT当前为矩阵解耦模式，此界面仅支持结构解耦传感器，未写入参数。"
        : $"写入或回读失败（驱动 {Status}，EtherCAT {Result.VendorError} / 0x{Result.VendorError:X}）。" +
          (Result.WriteAttempted == 0 ? "未写入参数。" : Uncertain
              ? $"原参数恢复未确认（驱动 {Result.RollbackStatus}，EtherCAT {Result.RollbackVendorError}），该通道已禁止测量，请重新保存并确认。"
              : "已恢复并校验原参数。") +
          (Result.VendorError == 32794 ? "请检查从站连接和 EtherCAT 状态；0x801A 表示工作计数错误。" : "");
}

internal static partial class NativeMethods
{
    private const string Library = "nl_acquisition";

    [LibraryImport(Library, EntryPoint = "nl_acquisition_create")]
    internal static partial IntPtr Create();

    [LibraryImport(Library, EntryPoint = "nl_acquisition_open",
        StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int Open(IntPtr context, uint boardAlias,
                                     uint channel, string eniPath);

    [LibraryImport(Library, EntryPoint = "nl_acquisition_open_configured",
        StringMarshalling = StringMarshalling.Utf8)]
    internal static unsafe partial int OpenConfigured(IntPtr context, uint boardAlias,
        uint channel, string eniPath, uint channelMask, float* sensitivity, float* range);

    [LibraryImport(Library, EntryPoint = "nl_acquisition_prepare", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int Prepare(IntPtr context, uint boardAlias, uint channel, string eniPath);
    [LibraryImport(Library, EntryPoint = "nl_acquisition_get_diagnostics")]
    internal static partial int GetDiagnostics(IntPtr context, out NativeEcatDiagnostics diagnostics);
    [LibraryImport(Library, EntryPoint = "nl_acquisition_request_preop")]
    internal static partial int RequestPreOp(IntPtr context);
    [LibraryImport(Library, EntryPoint = "nl_acquisition_enter_op")]
    internal static partial int EnterOp(IntPtr context);

    [LibraryImport(Library, EntryPoint = "nl_acquisition_poll")]
    internal static partial int Poll(IntPtr context, uint timeoutMs);

    [LibraryImport(Library, EntryPoint = "nl_acquisition_get_snapshot")]
    internal static partial int GetSnapshot(IntPtr context,
                                            out NativeSnapshot snapshot);

    [LibraryImport(Library, EntryPoint = "nl_acquisition_read_calibration_input")]
    internal static partial int ReadCalibrationInput(IntPtr context, uint channel, out NativeCalibrationInput result);

    [LibraryImport(Library, EntryPoint = "nl_acquisition_read_ft6a")]
    internal static partial int ReadFt6a(IntPtr context, uint channel, out NativeFt6ConfigResult result);

    [LibraryImport(Library, EntryPoint = "nl_acquisition_set_ft6a_structural")]
    internal static partial int SetFt6aStructural(IntPtr context, uint channel);

    [LibraryImport(Library, EntryPoint = "nl_acquisition_save_eeprom")]
    internal static partial int SaveEeprom(IntPtr context, out NativeEepromResult result);

    [LibraryImport(Library, EntryPoint = "nl_acquisition_configure_ft6a")]
    internal static partial int ConfigureFt6a(IntPtr context, uint channel,
        float sensitivity, float range, out NativeFt6ConfigResult result);

    [LibraryImport(Library, EntryPoint = "nl_acquisition_close")]
    internal static partial void Close(IntPtr context);

    [LibraryImport(Library, EntryPoint = "nl_acquisition_destroy")]
    internal static partial void Destroy(IntPtr context);
}
