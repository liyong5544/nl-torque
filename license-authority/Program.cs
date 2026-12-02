using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nl.Torque.Licensing;
using Nl.Torque.LicenseAuthority;

try
{
    if (args.Length >= 1 && args[0] == "serve")
    {
        var localRoot = Path.Combine(Directory.GetCurrentDirectory(), "license-authority", "private");
        var keyRoot = args.Length > 1 ? args[1] : Directory.Exists(localRoot) ? localRoot : Path.Combine(AppContext.BaseDirectory, "private");
        var passwordFile = args.Length > 2 ? args[2] : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "nl-torque-license-authority", "signing-key.password");
        var port = args.Length > 3 ? int.Parse(args[3]) : 18767;
        await LicenseAuthorityWeb.RunAsync(keyRoot, passwordFile, port);
    }
    else if (args.Length == 5 && args[0] == "initialize")
    {
        var root = Path.GetFullPath(args[1]);
        var backup = Path.GetFullPath(args[2]);
        var passwordFile = Path.GetFullPath(args[3]);
        if (root == backup || passwordFile.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            passwordFile.StartsWith(backup + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("密钥主目录、备份目录和口令目录需要分别保存。");
        Directory.CreateDirectory(root);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var gate = new FileStream(Path.Combine(root, "initialize.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        if (!File.Exists(passwordFile))
            PrivateFiles.WriteNew(passwordFile, Encoding.UTF8.GetBytes(Convert.ToBase64String(RandomNumberGenerator.GetBytes(48))));
        var password = File.ReadAllText(passwordFile).Trim();
        var keyPath = Path.Combine(root, "signing-key.encrypted.json");
        if (!File.Exists(keyPath))
            PrivateFiles.WriteNew(keyPath, JsonSerializer.SerializeToUtf8Bytes(SigningKeyVault.Create(password)));
        var envelope = SigningKeyVault.Read(keyPath);
        var seed = SigningKeyVault.Unlock(envelope, password);
        try
        {
            var backupPath = Path.Combine(backup, "signing-key.encrypted.json");
            var bytes = File.ReadAllBytes(keyPath);
            if (!File.Exists(backupPath)) PrivateFiles.WriteNew(backupPath, bytes);
            if (!File.ReadAllBytes(backupPath).SequenceEqual(bytes)) throw new InvalidDataException("现有备份与当前密钥不同。");
            var restored = SigningKeyVault.Unlock(SigningKeyVault.Read(backupPath), password);
            try { if (!CryptographicOperations.FixedTimeEquals(seed, restored)) throw new CryptographicException("备份恢复校验失败。"); }
            finally { CryptographicOperations.ZeroMemory(restored); }
            // Public-key integration contains only the key ID and public bytes.
            var publicPath = Path.GetFullPath(args[4]);
            var keys = File.Exists(publicPath)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(publicPath))! : new();
            if (keys.TryGetValue(envelope.KeyId, out var existing) && existing != envelope.PublicKey)
                throw new InvalidDataException("公钥编号冲突。");
            keys[envelope.KeyId] = envelope.PublicKey;
            var temporary = publicPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(keys, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temporary, publicPath, true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            _ = new LicenseIssueStore(Path.Combine(root, "records"));
            Console.WriteLine($"KeyId={envelope.KeyId}\nEncryptedKey={keyPath}\nVerifiedBackup={backupPath}\nPasswordFile={passwordFile}\nPublicKeys={publicPath}");
        }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }
    else if (args.Length == 6 && args[0] == "issue")
    {
        var envelope = SigningKeyVault.Read(Path.Combine(args[1], "signing-key.encrypted.json"));
        var seed = SigningKeyVault.Unlock(envelope, File.ReadAllText(args[2]).Trim());
        try
        {
            var payload = LicensePayload.CreatePermanent(args[4], args[3], envelope.KeyId, DateTimeOffset.UtcNow);
            var store = new LicenseIssueStore(Path.Combine(args[1], "records"));
            var document = store.Issue(payload, seed, new Dictionary<string, byte[]> { [envelope.KeyId] = Convert.FromBase64String(envelope.PublicKey) });
            Console.WriteLine($"RecordedLicenseId={payload.LicenseId}");
            var output = Path.Combine(args[5], payload.LicenseId + ".lic");
            PrivateFiles.WriteNew(output, document);
            Console.WriteLine($"LicenseFile={Path.GetFullPath(output)}\nExpiresAt={payload.ExpiresAt:O}");
        }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }
    else if (args.Length == 3 && args[0] == "check")
    {
        var envelope = SigningKeyVault.Read(Path.Combine(args[1], "signing-key.encrypted.json"));
        var seed = SigningKeyVault.Unlock(envelope, File.ReadAllText(args[2]).Trim());
        try
        {
            var payload = LicensePayload.CreateSevenDay(MachineIdentity.FromSerialNumber("selftest"), "密钥自检", envelope.KeyId, DateTimeOffset.UtcNow);
            var signed = LicenseDocument.Sign(payload, seed);
            LicenseDocument.VerifyForMachine(signed, payload.MachineId, payload.IssuedAt);
            Console.WriteLine("Embedded public key and encrypted signing key verified: " + envelope.KeyId);
        }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }
    else if (args.Length == 4 && args[0] == "export")
    {
        var store = new LicenseIssueStore(Path.Combine(args[1], "records"));
        PrivateFiles.WriteNew(args[3], store.Read(args[2]));
        Console.WriteLine("Exported=" + Path.GetFullPath(args[3]));
    }
    else if (args.Length == 2 && args[0] == "list")
    {
        Console.WriteLine(JsonSerializer.Serialize(new LicenseIssueStore(Path.Combine(args[1], "records")).List(),
            new JsonSerializerOptions { WriteIndented = true }));
    }
    else if (args.Length == 3 && args[0] == "backup-records")
    {
        new LicenseIssueStore(Path.Combine(args[1], "records")).Backup(args[2]);
        Console.WriteLine("RecordsBackup=" + Path.GetFullPath(args[2]));
    }
    else throw new ArgumentException("命令参数见 license-authority/README.md。");
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    Environment.ExitCode = 1;
}
