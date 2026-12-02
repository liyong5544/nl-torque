using Nl.Torque.Acquisition;
using Nl.Torque.Models;
using Nl.Torque.Sensors;

namespace Nl.Torque.Licensing;

// All host consumers receive this adapter, including the ISensorHardware entry points.
public sealed class LicensedAcquisitionAdapter : IAcquisitionAdapter, ISensorHardware
{
    private readonly IAcquisitionAdapter inner;
    private readonly LicenseGuard guard;
    private readonly CancellationTokenSource cancellation = new();
    private readonly Task monitor;
    private readonly SemaphoreSlim commands = new(1, 1);
    private int disposed;
    private volatile string? connectedMachineId;
    public LicensedAcquisitionAdapter(IAcquisitionAdapter inner, InstalledLicenseStore store, TimeProvider? clock = null)
    {
        this.inner = inner;
        guard = new(store, () => inner.MachineId, clock);
        inner.ConfigureAuthorization(RequireFeature);
        inner.SampleReceived += OnSample;
        if (inner.Hardware is { } hardware) hardware.SampleCaptured += OnHardwareSample;
        monitor = MonitorAsync();
    }
    public string? MachineId => inner.MachineId;
    public string Source => inner.Source;
    public bool Available => inner.Available;
    public bool IsConnecting => inner.IsConnecting;
    public string? ConnectionError => AuthorizationError(LicenseFeatures.Acquisition) ?? inner.ConnectionError;
    public string? ConnectionMessage => ConnectionError ?? inner.ConnectionMessage;
    public EcatDiagnostics? Diagnostics => inner.Diagnostics;
    public ISensorHardware? Hardware => inner.Hardware is null ? null : this;
    public string? AuthorizationError(string feature) => connectedMachineId is { } connected && connected != guard.MachineId
        ? "EtherCAT身份已变化，请停止当前操作并重新连接。" : guard.Error(feature);
    public void RefreshAuthorization()
    {
        try { guard.Refresh(); }
        catch (Exception error) { Console.Error.WriteLine("授权回读失败：" + error.Message); }
    }
    public void RequireFeature(string feature)
    {
        guard.Require(feature);
        if (AuthorizationError(feature) is { } reason) throw new LicenseAuthorizationException(reason);
    }
    public void ConfigureStartupProfiles(Func<IEnumerable<TorqueSensorProfile>> load, Action<TorqueSensorProfile, TorqueSensorProfile> save) => inner.ConfigureStartupProfiles(load, save);
    public event Action<AcquisitionSample>? SampleReceived;
    public event Action<SensorSample>? SampleCaptured;
    private void OnSample(AcquisitionSample sample)
    { if (AuthorizationError(LicenseFeatures.Acquisition) is null) SampleReceived?.Invoke(sample); }
    private void OnHardwareSample(SensorSample sample)
    { if (AuthorizationError(LicenseFeatures.Acquisition) is null) SampleCaptured?.Invoke(sample); }
    public AcquisitionStatus ReadStatus() => AuthorizationError(LicenseFeatures.Acquisition) is null ? inner.ReadStatus() : default;
    public Task RefreshDiagnosticsAsync() => inner.RefreshDiagnosticsAsync();
    public Task RequestPreOpAsync() => inner.RequestPreOpAsync();
    public async Task EnterOperationalAsync()
    {
        RequireFeature(LicenseFeatures.Acquisition);
        await inner.EnterOperationalAsync();
        RequireFeature(LicenseFeatures.Acquisition);
    }
    public async Task<int> StartAcquisitionAsync()
    {
        await commands.WaitAsync();
        try
        {
            guard.Require(LicenseFeatures.Acquisition);
            connectedMachineId = guard.MachineId;
            var result = await inner.StartAcquisitionAsync();
            RequireFeature(LicenseFeatures.Acquisition);
            return result;
        }
        catch
        {
            try { await inner.StopAcquisitionAsync(); }
            catch (Exception error) { Console.Error.WriteLine("采集启动回退失败：" + error.Message); }
            connectedMachineId = null;
            throw;
        }
        finally { commands.Release(); }
    }
    public async Task StopAcquisitionAsync()
    {
        await commands.WaitAsync();
        try { await inner.StopAcquisitionAsync(); connectedMachineId = null; }
        finally { commands.Release(); }
    }
    public async Task<int> StartAsync(string configurationPath)
    {
        await commands.WaitAsync();
        try
        {
            guard.Require(LicenseFeatures.Acquisition);
            connectedMachineId = guard.MachineId;
            var result = await inner.Hardware!.StartAsync(configurationPath);
            RequireFeature(LicenseFeatures.Acquisition);
            return result;
        }
        catch
        {
            try { await inner.StopAcquisitionAsync(); }
            catch (Exception error) { Console.Error.WriteLine("采集启动回退失败：" + error.Message); }
            connectedMachineId = null;
            throw;
        }
        finally { commands.Release(); }
    }
    public Task StopAsync() => StopAcquisitionAsync();
    public Task<SensorConfiguration> ReadConfigurationAsync(int channel)
    { RequireFeature(LicenseFeatures.Acquisition); return inner.Hardware!.ReadConfigurationAsync(channel); }
    public Task<CalibrationInputConfiguration> ReadCalibrationInputAsync(int channel)
    { RequireFeature(LicenseFeatures.Acquisition); return inner.Hardware!.ReadCalibrationInputAsync(channel); }
    public Task<ConfigurationResult> WriteConfigurationAsync(int channel, SensorConfiguration configuration)
    { RequireFeature(LicenseFeatures.Calibration); return inner.Hardware!.WriteConfigurationAsync(channel, configuration); }
    public Task<EepromSaveResult> SaveEepromAsync()
    { RequireFeature(LicenseFeatures.Calibration); return inner.Hardware!.SaveEepromAsync(); }

    private async Task MonitorAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellation.Token))
            {
                try
                {
                    RefreshAuthorization();
                    if (AuthorizationError(LicenseFeatures.Acquisition) is not null && (inner.IsConnecting || inner.ReadStatus().State is 1 or 3))
                        await StopAcquisitionAsync();
                }
                catch (Exception error) { Console.Error.WriteLine("授权状态检查失败：" + error.Message); }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        cancellation.Cancel();
        monitor.GetAwaiter().GetResult();
        inner.SampleReceived -= OnSample;
        if (inner.Hardware is { } hardware) hardware.SampleCaptured -= OnHardwareSample;
        inner.Dispose(); cancellation.Dispose(); commands.Dispose();
    }
}
