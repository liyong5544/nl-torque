using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Nl.Torque.Licensing;

public static class LicenseDocument
{
    public static IReadOnlyDictionary<string, byte[]> TrustedPublicKeys() => TrustedLicenseKeys.Load();

    public static LicensePayload Verify(ReadOnlySpan<byte> document) => Verify(document, TrustedLicenseKeys.Load());

    public static LicensePayload VerifyForMachine(ReadOnlySpan<byte> document, string machineId, DateTimeOffset now) =>
        VerifyForMachine(document, TrustedLicenseKeys.Load(), machineId, now);

    private static readonly byte[] Domain = Encoding.UTF8.GetBytes("NL-TORQUE-LICENSE\nv1\n");
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8
    };

    // privateSeed is an Ed25519 32-byte seed, supplied by the developer's signing tool.
    public static byte[] Sign(LicensePayload payload, ReadOnlySpan<byte> privateSeed)
    {
        ArgumentNullException.ThrowIfNull(payload);
        payload.Validate();
        LicenseFeatures.ValidateForIssuance(payload.Features);
        if (privateSeed.Length != 32) throw new ArgumentException("Ed25519 私钥种子必须为 32 字节。", nameof(privateSeed));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        if (bytes.Length > 8192) throw new FormatException("许可证内容过长。");
        var signer = new Ed25519Signer();
        signer.Init(true, new Ed25519PrivateKeyParameters(privateSeed));
        signer.BlockUpdate(Domain, 0, Domain.Length);
        signer.BlockUpdate(bytes, 0, bytes.Length);
        return JsonSerializer.SerializeToUtf8Bytes(new Envelope
        {
            Payload = Convert.ToBase64String(bytes), Signature = Convert.ToBase64String(signer.GenerateSignature())
        }, JsonOptions);
    }

    // Trust comes exclusively from the application's key ring. Never load a public key from the license.
    public static LicensePayload Verify(ReadOnlySpan<byte> document, IReadOnlyDictionary<string, byte[]> trustedKeys)
    {
        ArgumentNullException.ThrowIfNull(trustedKeys);
        if (document.Length is < 1 or > 16384) throw new FormatException("许可证文件大小无效。");
        var envelope = ReadObject<Envelope>(document);
        if (string.IsNullOrWhiteSpace(envelope.Payload) || string.IsNullOrWhiteSpace(envelope.Signature))
            throw new FormatException("许可证内容或签名为空。");
        var bytes = Convert.FromBase64String(envelope.Payload);
        var signature = Convert.FromBase64String(envelope.Signature);
        if (bytes.Length is < 1 or > 8192 || signature.Length != 64)
            throw new FormatException("许可证内容或签名长度无效。");
        var payload = ReadObject<LicensePayload>(bytes);
        if (payload.KeyId is null || !trustedKeys.TryGetValue(payload.KeyId, out var publicKey) || publicKey.Length != 32)
            throw new FormatException("许可证签名密钥不受信任。");
        var verifier = new Ed25519Signer();
        verifier.Init(false, new Ed25519PublicKeyParameters(publicKey));
        verifier.BlockUpdate(Domain, 0, Domain.Length);
        verifier.BlockUpdate(bytes, 0, bytes.Length);
        if (!verifier.VerifySignature(signature)) throw new FormatException("许可证签名无效。");
        payload.Validate();
        return payload;
    }

    public static LicensePayload VerifyForMachine(ReadOnlySpan<byte> document,
        IReadOnlyDictionary<string, byte[]> trustedKeys, string machineId, DateTimeOffset now)
    {
        var payload = Verify(document, trustedKeys);
        if (!MachineIdentity.TryNormalize(machineId, out var normalized) || payload.MachineId != normalized)
            throw new FormatException("许可证与当前EtherCAT不匹配。");
        if (now < payload.IssuedAt) throw new FormatException("许可证尚未生效，请检查系统时间。");
        if (payload.ExpiresAt.HasValue && now >= payload.ExpiresAt.Value)
            throw new FormatException("许可证已到期。");
        return payload;
    }

    private static T ReadObject<T>(ReadOnlySpan<byte> bytes)
    {
        using var json = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 8 });
        if (json.RootElement.ValueKind != JsonValueKind.Object)
            throw new FormatException("许可证必须为 JSON 对象。");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in json.RootElement.EnumerateObject())
            if (!names.Add(property.Name)) throw new FormatException("许可证包含重复字段。");
        return JsonSerializer.Deserialize<T>(bytes, JsonOptions) ?? throw new FormatException("许可证内容为空。");
    }

    private sealed record Envelope
    {
        public required string Payload { get; init; }
        public required string Signature { get; init; }
    }
}
