using Nl.Torque.Sensors;
using Nl.Torque.Models;

namespace Nl.Torque.Acquisition;

public interface IAcquisitionAdapter : IDisposable
{
    void ConfigureStartupProfiles(Func<IEnumerable<TorqueSensorProfile>> load,
        Action<TorqueSensorProfile, TorqueSensorProfile> save) { }
    string? MachineId => null;
    void ConfigureAuthorization(Action<string> require) { }
    void RefreshAuthorization() { }
    string? AuthorizationError(string feature) => null;
    void RequireFeature(string feature)
    {
        if (AuthorizationError(feature) is { } reason) throw new Nl.Torque.Licensing.LicenseAuthorizationException(reason);
    }
    string Source { get; }
    bool Available { get; }
    bool IsConnecting => false;
    string? ConnectionMessage => null;
    string? ConnectionError => null;
    EcatDiagnostics? Diagnostics => null;
    Task RefreshDiagnosticsAsync() => throw new InvalidOperationException("当前平台不支持 EtherCAT 诊断。");
    Task RequestPreOpAsync() => throw new InvalidOperationException("当前平台不支持 EtherCAT 状态切换。");
    Task EnterOperationalAsync() => throw new InvalidOperationException("当前平台不支持 EtherCAT 状态切换。");
    ISensorHardware? Hardware { get; }
    Task StopAcquisitionAsync();
    Task<int> StartAcquisitionAsync();
    event Action<AcquisitionSample>? SampleReceived;
    AcquisitionStatus ReadStatus();
}

public class UnavailableAcquisitionAdapter : IAcquisitionAdapter
{
    private readonly string source;
    private readonly string reason;
    public UnavailableAcquisitionAdapter(string source = "unavailable", string reason = "当前平台没有兼容的EtherCAT适配器。")
    { this.source = source; this.reason = reason; }
    public string Source => source;
    public bool Available => false;
    public ISensorHardware? Hardware => null;
    public Task StopAcquisitionAsync() => Task.CompletedTask;
    public Task<int> StartAcquisitionAsync() => throw new InvalidOperationException(reason);
    public event Action<AcquisitionSample>? SampleReceived { add { } remove { } }
    public AcquisitionStatus ReadStatus() => default;
    public void Dispose() { }
}

public readonly record struct AcquisitionSample(AcquisitionStatus Status, double[] Values);

public sealed record EcatSlaveDiagnostic(int Index, int StateResult, int? State, int AlResult, int? AlCode);
public sealed record EcatChannelDiagnostic(int Channel, int Result, int VendorError, int? Mode, double? Sensitivity, double? Range);
public sealed record EcatDiagnostics(DateTimeOffset CheckedAt, int Result, int MasterResult, int? MasterState,
    EcatSlaveDiagnostic[] Slaves, EcatChannelDiagnostic[] Channels)
{
    public bool CanEnterOp => Result == 0 && MasterResult == 0 && MasterState == 2 &&
        Slaves.Length is 1 or 2 && Slaves.All(s => s.StateResult == 0 && s.State == 2 && s.AlResult == 0 && s.AlCode == 0) &&
        Channels.Length == 6 && Channels.All(c => c.Result == 0 && c.Mode is 0 or 1 &&
            (c.Mode == 1 || c.Sensitivity is > 0 and < double.PositiveInfinity) &&
            c.Range is > 0 and < double.PositiveInfinity);
}

// Platform-neutral copy of the status values used by the host.
public struct AcquisitionStatus
{
    public int State, DriverError, VendorError;
    public uint CycleUs, AuxiliaryReadyMask, ReadyMask;
    public ulong TimestampNs, SampleCount, DroppedSamples;
    public bool DroppedSamplesKnown;
    public double Fx, Fy, Fz, Tx, Ty, Tz;
    public double? AngleDegrees;
    public readonly double Channel(int index) => index switch
    { 0 => Fx, 1 => Fy, 2 => Fz, 3 => Tx, 4 => Ty, 5 => Tz, _ => 0 };
}
