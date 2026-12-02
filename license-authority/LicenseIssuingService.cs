using System.Security.Cryptography;
using Nl.Torque.Licensing;

namespace Nl.Torque.LicenseAuthority;

public sealed record IssueRequest(string RequestId, string CustomerName, string MachineId, string[]? Features = null, int? DurationDays = null, string? ReplacesLicenseId = null);

public sealed class LicenseIssuingService : IDisposable
{
    private readonly EncryptedSigningKey envelope;
    private readonly LicenseIssueStore store;
    private readonly object sync = new();
    private byte[]? seed;
    public string KeyId => envelope.KeyId;
    public bool Unlocked { get { lock (sync) return seed is not null; } }

    public LicenseIssuingService(string root)
    {
        envelope = SigningKeyVault.Read(Path.Combine(root, "signing-key.encrypted.json"));
        store = new LicenseIssueStore(Path.Combine(root, "records"));
    }

    public void Unlock(string password)
    {
        var unlocked = SigningKeyVault.Unlock(envelope, password);
        lock (sync)
        {
            if (seed is not null) CryptographicOperations.ZeroMemory(seed);
            seed = unlocked;
        }
    }

    public void Lock()
    {
        lock (sync)
        {
            if (seed is not null) CryptographicOperations.ZeroMemory(seed);
            seed = null;
        }
    }

    public LicensePayload Issue(IssueRequest request)
    {
        if (!Guid.TryParseExact(request.RequestId, "D", out var requestId)) throw new ArgumentException("签发请求编号无效。");
        if (string.IsNullOrWhiteSpace(request.CustomerName))
            throw new ArgumentException("请输入客户名称。");
        if (request.DurationDays is < 1 or > 36500) throw new ArgumentException("授权天数需要在 1–36500 之间。");
        var draft = LicensePayload.CreateSevenDay(request.MachineId, request.CustomerName, envelope.KeyId, DateTimeOffset.UtcNow);
        var payload = draft with
        {
            LicenseId = "LIC-" + requestId.ToString("N").ToUpperInvariant(),
            ExpiresAt = request.DurationDays.HasValue ? draft.IssuedAt.AddDays(request.DurationDays.Value) : null
        };
        lock (sync)
        {
            if (seed is null) throw new InvalidOperationException("请先解锁签名私钥。");
            if (!string.IsNullOrEmpty(request.ReplacesLicenseId))
            {
                var previous = store.List().SingleOrDefault(row => row.LicenseId == request.ReplacesLicenseId)
                    ?? throw new ArgumentException("原授权记录不存在。");
                if (previous.MachineId == payload.MachineId) throw new ArgumentException("换卡重签需要填写新采集卡的机器码。");
            }
            byte[]? existing = null;
            try { existing = store.Read(payload.LicenseId); }
            catch (KeyNotFoundException) { }
            if (existing is not null)
            {
                var original = LicenseDocument.Verify(existing, Keys());
                var expectedExpiry = request.DurationDays.HasValue ? original.IssuedAt.AddDays(request.DurationDays.Value) : (DateTimeOffset?)null;
                if (original.CustomerName != payload.CustomerName || original.MachineId != payload.MachineId ||
                    !original.Features.SequenceEqual(payload.Features) || original.ExpiresAt != expectedExpiry ||
                    store.List().Single(row => row.LicenseId == original.LicenseId).ReplacesLicenseId != request.ReplacesLicenseId)
                    throw new ArgumentException("签发请求编号已用于其他授权，请重新提交。");
                store.EnsureAutomaticBackup();
                return original;
            }
            _ = store.Issue(payload, seed, Keys(), request.ReplacesLicenseId);
            return payload;
        }
    }

    public IReadOnlyList<LicenseIssueSummary> List() => store.List();
    public byte[] Read(string id) => store.Read(id);
    public byte[] ReadCsv() => store.ReadCsv();
    public IReadOnlyList<LicenseBackupInfo> ListBackups() => store.ListBackups();
    public void RestoreBackup(string name) { lock (sync) store.RestoreBackup(name, Keys()); }
    private Dictionary<string, byte[]> Keys()
    {
        var keys = LicenseDocument.TrustedPublicKeys().ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        keys[envelope.KeyId] = Convert.FromBase64String(envelope.PublicKey);
        return keys;
    }
    public void Dispose() => Lock();
}
