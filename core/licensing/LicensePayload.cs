using System.Text.Json.Serialization;

namespace Nl.Torque.Licensing;

public sealed record LicensePayload
{
    [JsonRequired]
    public int LicenseVersion { get; init; } = 1;
    [JsonRequired]
    public string ProductId { get; init; } = MachineIdentity.ProductId;
    [JsonRequired]
    public int MachineIdVersion { get; init; } = MachineIdentity.RuleVersion;
    public required string MachineId { get; init; }
    public required string LicenseId { get; init; }
    public required string CustomerName { get; init; }
    public required string KeyId { get; init; }
    public required string[] Features { get; init; }
    public required DateTimeOffset IssuedAt { get; init; }
    public required DateTimeOffset? ExpiresAt { get; init; }

    public static LicensePayload CreateSevenDay(string machineId, string customerName, string keyId,
        DateTimeOffset issuedAt, IEnumerable<string>? features = null)
    {
        if (!MachineIdentity.TryNormalize(machineId, out var normalized))
            throw new ArgumentException("机器码格式无效。", nameof(machineId));
        var issued = DateTimeOffset.FromUnixTimeSeconds(issuedAt.ToUnixTimeSeconds());
        var payload = new LicensePayload
        {
            MachineId = normalized, CustomerName = customerName.Trim(), KeyId = keyId.Trim(),
            LicenseId = "LIC-" + Guid.NewGuid().ToString("N").ToUpperInvariant(),
            // Preserve the optional argument for source compatibility; current issuance always grants the product.
            Features = LicenseFeatures.All.Order(StringComparer.Ordinal).ToArray(),
            IssuedAt = issued, ExpiresAt = issued.AddDays(7)
        };
        payload.Validate();
        LicenseFeatures.ValidateForIssuance(payload.Features);
        return payload;
    }

    public static LicensePayload CreatePermanent(string machineId, string customerName, string keyId,
        DateTimeOffset issuedAt, IEnumerable<string>? features = null) =>
        CreateSevenDay(machineId, customerName, keyId, issuedAt, features) with { ExpiresAt = null };

    internal void Validate()
    {
        if (LicenseVersion != 1 || ProductId != MachineIdentity.ProductId || MachineIdVersion != MachineIdentity.RuleVersion)
            throw new FormatException("不支持的许可证版本或产品。");
        if (!MachineIdentity.TryNormalize(MachineId, out var normalized) || normalized != MachineId)
            throw new FormatException("许可证机器码格式无效。");
        if (string.IsNullOrWhiteSpace(LicenseId) || LicenseId.Length > 80 ||
            string.IsNullOrWhiteSpace(CustomerName) || CustomerName.Length > 200 ||
            string.IsNullOrWhiteSpace(KeyId) || KeyId.Length > 80)
            throw new FormatException("许可证编号、客户名称或密钥编号无效。");
        if (Features is null || Features.Length == 0 || Features.Length > LicenseFeatures.All.Count ||
            Features.Distinct(StringComparer.Ordinal).Count() != Features.Length ||
            Features.Any(f => !LicenseFeatures.All.Contains(f, StringComparer.Ordinal)))
            throw new FormatException("许可证授权功能无效。");
        if (IssuedAt == default || IssuedAt.Offset != TimeSpan.Zero ||
            (ExpiresAt.HasValue && (ExpiresAt.Value.Offset != TimeSpan.Zero || ExpiresAt <= IssuedAt)))
            throw new FormatException("许可证时间无效，时间必须使用 UTC 且到期时间晚于签发时间。");
    }
}

public static class LicenseFeatures
{
    public static void ValidateForIssuance(string[] features)
    {
        if (features.Length != All.Count || !All.All(feature => features.Contains(feature, StringComparer.Ordinal)))
            throw new FormatException("统一授权必须包含全部软件功能。");
    }
    public const string Acquisition = "acquisition";
    public const string TorqueTest = "torque-test";
    public const string Calibration = "calibration";
    public static IReadOnlyList<string> All { get; } = Array.AsReadOnly(new[] { Acquisition, TorqueTest, Calibration });
}
