using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Parameters;

namespace Nl.Torque.LicenseAuthority;

public sealed record EncryptedSigningKey(int Version, string KeyId, string PublicKey,
    int Iterations, string Salt, string Nonce, string Ciphertext, string Tag);

public static class SigningKeyVault
{
    private const int Iterations = 600_000;

    public static EncryptedSigningKey Create(string password)
    {
        var seed = RandomNumberGenerator.GetBytes(32);
        try
        {
            var publicKey = new Ed25519PrivateKeyParameters(seed).GeneratePublicKey().GetEncoded();
            var id = "tq-" + Convert.ToHexString(SHA256.HashData(publicKey).AsSpan(0, 12)).ToLowerInvariant();
            var salt = RandomNumberGenerator.GetBytes(16);
            var nonce = RandomNumberGenerator.GetBytes(12);
            var key = Derive(password, salt, Iterations);
            try
            {
                var ciphertext = new byte[32]; var tag = new byte[16];
                var pub = Convert.ToBase64String(publicKey);
                using var aes = new AesGcm(key, 16);
                aes.Encrypt(nonce, seed, ciphertext, tag, AssociatedData(id, pub));
                return new(1, id, pub, Iterations, Convert.ToBase64String(salt), Convert.ToBase64String(nonce),
                    Convert.ToBase64String(ciphertext), Convert.ToBase64String(tag));
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    public static byte[] Unlock(EncryptedSigningKey envelope, string password)
    {
        if (envelope.Version != 1 || envelope.Iterations != Iterations)
            throw new FormatException("不支持的密钥文件版本或 KDF 参数。");
        var salt = Convert.FromBase64String(envelope.Salt);
        var nonce = Convert.FromBase64String(envelope.Nonce);
        var ciphertext = Convert.FromBase64String(envelope.Ciphertext);
        var tag = Convert.FromBase64String(envelope.Tag);
        if (salt.Length != 16 || nonce.Length != 12 || ciphertext.Length != 32 || tag.Length != 16)
            throw new FormatException("加密密钥长度无效。");
        var key = Derive(password, salt, envelope.Iterations);
        var seed = new byte[32];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, ciphertext, tag, seed, AssociatedData(envelope.KeyId, envelope.PublicKey));
            var publicKey = new Ed25519PrivateKeyParameters(seed).GeneratePublicKey().GetEncoded();
            if (Convert.ToBase64String(publicKey) != envelope.PublicKey)
                throw new CryptographicException("公钥与私钥不匹配。");
            return seed;
        }
        catch { CryptographicOperations.ZeroMemory(seed); throw; }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public static EncryptedSigningKey Read(string path) =>
        JsonSerializer.Deserialize<EncryptedSigningKey>(File.ReadAllBytes(path)) ?? throw new FormatException("密钥文件为空。");

    private static byte[] Derive(string password, byte[] salt, int iterations)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 24)
            throw new ArgumentException("密钥口令至少需要 24 个字符。");
        return Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);
    }
    private static byte[] AssociatedData(string id, string publicKey) =>
        Encoding.UTF8.GetBytes($"NL-TORQUE-KEY\nv1\n{id}\n{publicKey}");
}

internal static class PrivateFiles
{
    internal static void WriteNew(string path, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, options))
            {
                file.Write(bytes);
                file.Flush(true);
            }
            File.Move(temporary, path, false);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
