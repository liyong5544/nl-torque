using System.Text.Json;

namespace Nl.Torque.Licensing;

internal static class TrustedLicenseKeys
{
    internal static IReadOnlyDictionary<string, byte[]> Load()
    {
        using var stream = typeof(TrustedLicenseKeys).Assembly.GetManifestResourceStream("Nl.Torque.Licensing.trusted-public-keys.json")
            ?? throw new InvalidOperationException("缺少内置授权公钥。");
        var encoded = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)
            ?? throw new InvalidOperationException("内置授权公钥无效。");
        return encoded.ToDictionary(pair => pair.Key, pair => Convert.FromBase64String(pair.Value), StringComparer.Ordinal);
    }
}
