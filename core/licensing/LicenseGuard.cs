namespace Nl.Torque.Licensing;

public sealed class LicenseAuthorizationException(string message) : InvalidOperationException(message);

public sealed class LicenseGuard
{
    private readonly InstalledLicenseStore store;
    private readonly Func<string?> machineId;
    private readonly TimeProvider clock;
    private readonly object sync = new();
    private InstalledLicenseStatus status;

    public LicenseGuard(InstalledLicenseStore store, Func<string?> machineId, TimeProvider? clock = null)
    {
        this.store = store; this.machineId = machineId; this.clock = clock ?? TimeProvider.System;
        status = store.Read(machineId(), this.clock.GetUtcNow());
    }

    public string? MachineId => Volatile.Read(ref status).MachineId;

    public InstalledLicenseStatus Refresh()
    {
        lock (sync)
        {
            try
            {
                var current = store.Read(machineId(), clock.GetUtcNow());
                Volatile.Write(ref status, current);
                return current;
            }
            catch
            {
                Volatile.Write(ref status, status with { Authorized = false, Status = "unreadable", Reason = "授权检查失败，请检查EtherCAT和许可证文件。" });
                throw;
            }
        }
    }

    // Sample callbacks use the cached verified document and an exact current-time check.
    // Hardware identity and file contents are refreshed by the adapter every 500 ms.
    public string? Error(string feature)
    {
        var current = Volatile.Read(ref status);
        if (!current.Authorized) return current.Reason;
        var now = clock.GetUtcNow();
        if (current.ProtectedTimeFloor.HasValue && now.AddMinutes(1) < current.ProtectedTimeFloor.Value)
            return "系统时间发生回退，请校准时间后重新验证授权。";
        var effectiveNow = current.ProtectedTimeFloor > now ? current.ProtectedTimeFloor.Value : now;
        if (now < current.IssuedAt) return "许可证尚未生效，请检查系统时间。";
        if (current.ExpiresAt.HasValue && effectiveNow >= current.ExpiresAt.Value) return current.IsTrial ? "7 天试用已到期，请导入正式许可证。" : "许可证已到期，请重新授权。";
        return null; // A valid product license unlocks every function, including legacy licenses.
    }

    public void Require(string feature)
    {
        Refresh();
        if (Error(feature) is { } reason) throw new LicenseAuthorizationException(reason);
    }
}
