using System.Security.Cryptography;
using System.Text.Json;

namespace Nl.Torque.Licensing;

public sealed record InstalledLicenseStatus(string? MachineId, bool HardwareConnected, bool Authorized,
    string Status, string Reason, string? CustomerName, string? LicenseId, DateTimeOffset? IssuedAt,
    DateTimeOffset? ExpiresAt, string[] Features)
{
    public bool IsTrial { get; init; }
    public string? Warning { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset? ProtectedTimeFloor { get; init; }
}

public sealed class InstalledLicenseStore
{
    private readonly string path;
    private readonly TrialLicenseStore trial;
    private readonly object sync = new();
    private readonly IReadOnlyDictionary<string, byte[]>? trustedKeys;

    public InstalledLicenseStore(string dataDirectory, IReadOnlyDictionary<string, byte[]>? trustedKeys = null, string? protectionDirectory = null)
    {
        path = Path.Combine(dataDirectory, "license.lic");
        trial = new(dataDirectory, protectionDirectory);
        this.trustedKeys = trustedKeys;
    }

    public InstalledLicenseStatus Read(string? machineId, DateTimeOffset now)
    {
        lock (sync)
        {
            try
            {
                if (!File.Exists(path)) return trial.Read(machineId, now);
                if (new FileInfo(path).Length > 16384) throw new FormatException("许可证文件大小无效。");
                return Evaluate(Verify(File.ReadAllBytes(path)), machineId, now, installed: true);
            }
            catch (Exception error) when (error is FormatException or JsonException or CryptographicException or ArgumentException)
            { return Failure(machineId, "invalid", "许可证或试用记录校验失败。" + error.Message); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { return Failure(machineId, "unreadable", "授权保护记录读写失败，请检查访问权限或恢复备份。"); }
        }
    }

    public InstalledLicenseStatus Import(byte[] document, string? machineId, DateTimeOffset now)
    {
        var payload = Verify(document);
        var beforeImport = Evaluate(payload, machineId, now, installed: false);
        if (!beforeImport.Authorized) throw new FormatException(beforeImport.Reason);
        lock (sync)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(document);
                    file.Flush(true);
                }
                if (File.Exists(path))
                {
                    // Preserve the previous usable license before publishing its replacement.
                    var previous = Read(machineId, now);
                    if (previous.Authorized)
                    {
                        var backup = path + ".previous.lic";
                        var backupTemporary = backup + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        try
                        {
                            using (var file = new FileStream(backupTemporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            {
                                file.Write(File.ReadAllBytes(path));
                                file.Flush(true);
                            }
                            File.Move(backupTemporary, backup, true);
                        }
                        finally { if (File.Exists(backupTemporary)) File.Delete(backupTemporary); }
                    }
                }
                File.Move(temporary, path, true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            return Read(machineId, now);
        }
    }

    private InstalledLicenseStatus Evaluate(LicensePayload payload, string? machineId, DateTimeOffset now, bool installed)
    {
        var (status, reason) = CheckHardwareAndTime(payload, machineId, now);
        LicenseUsageObservation? observed = null;
        string? warning = null;
        if (payload.MachineId == machineId)
        {
            try
            {
                observed = trial.ObserveSigned(machineId, now, payload.ExpiresAt, installed);
                warning = observed.Warning;
                if (payload.ExpiresAt.HasValue && observed.ClockRolledBack)
                    (status, reason) = ("clock-error", "系统时间发生回退，请校准时间后重新验证授权。");
                else if (payload.ExpiresAt.HasValue && observed.EffectiveNow >= payload.ExpiresAt.Value)
                    (status, reason) = ("expired", "许可证已到期，请联系开发者续期。");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or JsonException or CryptographicException)
            {
                if (payload.ExpiresAt.HasValue)
                    (status, reason) = ("unreadable", "限时授权的受保护时间记录不可用，请检查权限或恢复备份。");
                else warning = "永久许可证已验证，试用保护记录未能更新，请检查保护存储。";
            }
        }
        return new(machineId, !string.IsNullOrEmpty(machineId), status == "valid", status, reason,
            payload.CustomerName, payload.LicenseId, payload.IssuedAt, payload.ExpiresAt, LicenseFeatures.All.ToArray())
        { Warning = warning, ProtectedTimeFloor = payload.ExpiresAt.HasValue ? observed?.State.LastSeenAt : null };
    }
    private static InstalledLicenseStatus Failure(string? machineId, string status, string reason) =>
        new(machineId, !string.IsNullOrEmpty(machineId), false, status, reason, null, null, null, null, []);

    private LicensePayload Verify(byte[] document) => trustedKeys is null
        ? LicenseDocument.Verify(document) : LicenseDocument.Verify(document, trustedKeys);

    private static (string Status, string Reason) CheckHardwareAndTime(LicensePayload payload, string? machineId, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(machineId)) return ("hardware-unavailable", "EtherCAT未识别，无法核对许可证。请检查EtherCAT及驱动。");
        if (!MachineIdentity.TryNormalize(machineId, out var normalized) || payload.MachineId != normalized)
            return ("hardware-mismatch", "许可证与当前EtherCAT不匹配，请申请对应机器码的许可证。");
        if (now < payload.IssuedAt) return ("not-yet-valid", "许可证尚未生效，请检查系统时间。");
        if (payload.ExpiresAt.HasValue && now >= payload.ExpiresAt.Value)
            return ("expired", "许可证已到期，请联系开发者续期并导入新许可证。");
        return ("valid", "许可证有效。");
    }
}
