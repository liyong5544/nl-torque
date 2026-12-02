using Nl.Torque.Acquisition;
using Nl.Torque.Sensors;
using Nl.Torque.Services;

// Windows adapter over v2: direct raw samples and FT6A configuration only.
// Nothing starts the device or writes configuration until a caller invokes it.
internal sealed class WindowsTorqueAcquisitionAdapter : IAcquisitionAdapter, ISensorHardware
{
    private readonly AcquisitionService service = new();
    private volatile string? connectionMessage;
    private volatile string? connectionError;
    public void ConfigureStartupProfiles(Func<IEnumerable<Nl.Torque.Models.TorqueSensorProfile>> load,
        Action<Nl.Torque.Models.TorqueSensorProfile, Nl.Torque.Models.TorqueSensorProfile> save) => service.ConfigureStartupProfiles(load, save);
    public void ConfigureAuthorization(Action<string> require) => service.ConfigureAuthorization(require);
    public string? MachineId => ZlgMachineIdentity.Read(0);
    public string Source => "v2-acquisition";
    public bool Available => true;
    public bool IsConnecting => service.IsConnecting && (service.LastSnapshot.State != 3 || service.IsChecking);
    public EcatDiagnostics? Diagnostics => service.Diagnostics;
    public Task RefreshDiagnosticsAsync() => service.RefreshDiagnosticsAsync();
    public Task RequestPreOpAsync() => service.RequestPreOpAsync();
    public Task EnterOperationalAsync() => service.EnterOperationalAsync();
    public string? ConnectionMessage => connectionError ?? connectionMessage;
    public string? ConnectionError => connectionError;
    public ISensorHardware Hardware => this;
    public Task StopAcquisitionAsync() => service.StopAsync();
    public Task<int> StartAcquisitionAsync()
    {
        var path = Environment.GetEnvironmentVariable("NL_V3_ENI_PATH") ?? Path.Combine(AppContext.BaseDirectory, "configuration", "default_eni.xml");
        if (!File.Exists(path))
        {
            connectionError = "缺少EtherCAT配置文件，请设置 NL_V3_ENI_PATH。";
            throw new InvalidOperationException(connectionError);
        }
        return StartAsync(path);
    }
    public event Action<SensorSample>? SampleCaptured;
    public event Action<AcquisitionSample>? SampleReceived;
    public WindowsTorqueAcquisitionAdapter()
    {
        service.SampleCaptured += OnSample;
        service.StatusChanged += OnStatusChanged;
    }
    private void OnStatusChanged(object? sender, string message)
    {
        connectionMessage = message;
        if (service.LastSnapshot.State == 1) connectionError = null;
    }
    private void OnSample(object? sender, NativeSnapshot s)
    {
        SampleCaptured?.Invoke(new SensorSample(s.State, s.Ft6AReadyMask, s.TimestampNs, s.Ft6ADroppedSamples, [s.Fx, s.Fy, s.Fz, s.Tx, s.Ty, s.Tz], DroppedSamplesKnown: false));
        SampleReceived?.Invoke(new AcquisitionSample(ConvertStatus(s), [s.Fx, s.Fy, s.Fz, s.Tx, s.Ty, s.Tz]));
    }
    // Angle hardware driver is not implemented; no readings are simulated.
    private static double? ReadAngleDegrees(NativeSnapshot snapshot) => null;

    public AcquisitionStatus ReadStatus() => ConvertStatus(service.LastSnapshot);
    private static AcquisitionStatus ConvertStatus(NativeSnapshot s) => new() {
        State = s.State, DriverError = s.DriverError, VendorError = s.VendorError,
        CycleUs = s.MainCycleUs, AuxiliaryReadyMask = s.Enc4AReadyMask, ReadyMask = s.Ft6AReadyMask,
        TimestampNs = s.TimestampNs, SampleCount = s.Ft6ASampleCount, DroppedSamples = s.Ft6ADroppedSamples, DroppedSamplesKnown = false,
        Fx = s.Fx, Fy = s.Fy, Fz = s.Fz, Tx = s.Tx, Ty = s.Ty, Tz = s.Tz,
        AngleDegrees = ReadAngleDegrees(s)
    };
    public async Task<int> StartAsync(string configurationPath)
    {
        connectionError = null;
        try
        {
            var result = await service.StartAsync(configurationPath);
            if (result != 0) connectionError = $"EtherCAT 连接失败（{result}）。";
            return result;
        }
        catch (Exception error) { connectionError = error.Message; throw; }
    }
    public Task<EepromSaveResult> SaveEepromAsync() => service.SaveEepromAsync();
    public Task StopAsync() => service.StopAsync();
    public Task<CalibrationInputConfiguration> ReadCalibrationInputAsync(int channel) => service.ReadCalibrationInputAsync(channel);
    public async Task<SensorConfiguration> ReadConfigurationAsync(int channel)
    {
        var actual = await service.ReadFt6aAsync(channel);
        return new SensorConfiguration(actual.Sensitivity, actual.Range);
    }
    public async Task<ConfigurationResult> WriteConfigurationAsync(int channel, SensorConfiguration configuration)
    {
        var write = await service.ConfigureFt6aAsync(channel, configuration.Sensitivity, configuration.Range);
        var r = write.Result;
        return new ConfigurationResult(write.Succeeded, write.Uncertain, r.Changed != 0,
            new SensorConfiguration(r.PreviousSensitivity, r.PreviousRange),
            new SensorConfiguration(r.Sensitivity, r.Range), write.Succeeded ? null : write.ErrorMessage);
    }
    public void Dispose() { service.SampleCaptured -= OnSample; service.StatusChanged -= OnStatusChanged; service.Dispose(); }
}

