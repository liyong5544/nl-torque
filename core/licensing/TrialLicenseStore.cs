namespace Nl.Torque.Licensing;

internal sealed class TrialLicenseStore(string directory, string? protectionDirectory)
{
    private readonly ProtectedLicenseState usage = new(directory, protectionDirectory);

    internal LicenseUsageObservation ObserveSigned(string machineId, DateTimeOffset now, DateTimeOffset? deadline, bool installed) =>
        usage.Observe(machineId, now, installed, deadline, trial: false);

    internal InstalledLicenseStatus Read(string? machineId, DateTimeOffset now)
    {
        if (!MachineIdentity.TryNormalize(machineId, out var normalized))
            return new(machineId, false, false, "hardware-unavailable", "EtherCAT未识别，识别成功后开始 7 天试用。", null, null, null, null, []) { IsTrial = true };
        var observed = usage.Observe(normalized, now, signedUse: false, deadline: null, trial: true);
        var state = observed.State;
        var expiry = state.StartedAt.AddDays(7);
        var status = "trial";
        var reason = $"7 天试用中，剩余 {(int)Math.Ceiling((expiry - observed.EffectiveNow).TotalDays)} 天，可导入正式许可证。";
        if (state.SignedLicenseInstalled) { status = "missing"; reason = "正式许可证缺失，请重新导入许可证。"; }
        else if (state.MachineId != normalized) { status = "trial-hardware-mismatch"; reason = "试用已绑定其他EtherCAT，请使用原EtherCAT或导入正式许可证。"; }
        else if (observed.ClockRolledBack || now < state.StartedAt) { status = "trial-clock-error"; reason = "系统时间发生回退，请校准时间或导入正式许可证。"; }
        else if (state.TrialExpired || observed.EffectiveNow >= expiry) { status = "trial-expired"; reason = "7 天试用已到期，请导入正式许可证。"; }
        return new(normalized, true, status == "trial", status, reason, null, null, state.StartedAt, expiry, LicenseFeatures.All.ToArray())
        { IsTrial = !state.SignedLicenseInstalled, Warning = observed.Warning, ProtectedTimeFloor = state.LastSeenAt };
    }
}
