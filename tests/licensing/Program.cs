using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json;
using Nl.Torque.Licensing;
using Nl.Torque.LicenseAuthority;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

// RFC 8032 section 7.1, TEST 1. This published seed is exclusively a test fixture.
var seed = Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
var key = new Ed25519PrivateKeyParameters(seed);
var publicKey = key.GeneratePublicKey().GetEncoded();
Check(Convert.ToHexString(publicKey).ToLowerInvariant() == "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a", "RFC public key");
var signer = new Ed25519Signer(); signer.Init(true, key);
Check(Convert.ToHexString(signer.GenerateSignature()).ToLowerInvariant() ==
    "e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b", "RFC signature");
var machine = MachineIdentity.FromSerialNumber("801700042250712000050");
var issued = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.FromHours(8));
var payload = LicensePayload.CreateSevenDay(machine, "测试客户", "test-key", issued);
Check(payload.ExpiresAt == payload.IssuedAt.AddDays(7) && payload.IssuedAt.Offset == TimeSpan.Zero, "seven days UTC");
var keys = new Dictionary<string, byte[]> { ["test-key"] = publicKey };
var document = LicenseDocument.Sign(payload, seed);
var verified = LicenseDocument.VerifyForMachine(document, keys, machine, payload.IssuedAt);
Check(verified.CustomerName == "测试客户" && verified.Features.Length == 3, "roundtrip");
Check(document.SequenceEqual(LicenseDocument.Sign(payload, seed)), "deterministic bytes");
LicenseDocument.VerifyForMachine(document, keys, machine, payload.ExpiresAt!.Value.AddTicks(-1));
Reject(() => LicenseDocument.VerifyForMachine(document, keys, machine, payload.ExpiresAt.Value), "expiry boundary");
Reject(() => LicenseDocument.VerifyForMachine(document, keys, machine, payload.IssuedAt.AddTicks(-1)), "not yet valid");
Reject(() => LicenseDocument.VerifyForMachine(document, keys, MachineIdentity.FromSerialNumber("123"), payload.IssuedAt), "wrong hardware");
Reject(() => LicenseDocument.Verify(document, new Dictionary<string, byte[]>()), "unknown key");
Reject(() => LicenseDocument.Verify(document), "published test key is not trusted by customer software");
var outer = JsonNode.Parse(document)!.AsObject();
var inner = JsonNode.Parse(Convert.FromBase64String(outer["payload"]!.GetValue<string>()))!.AsObject();
foreach (var field in new[] { "customerName", "machineId", "keyId", "expiresAt", "features" })
{
    var modified = inner.DeepClone().AsObject();
    modified[field] = field == "features" ? new JsonArray("acquisition") : JsonValue.Create("modified");
    var envelope = outer.DeepClone().AsObject();
    envelope["payload"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(modified.ToJsonString()));
    Reject(() => LicenseDocument.Verify(Encoding.UTF8.GetBytes(envelope.ToJsonString()), keys), "tampered " + field);
}
Reject(() => LicenseDocument.Sign(payload with { Features = ["unknown"] }, seed), "invalid feature");
Reject(() => LicenseDocument.Sign(payload with { Features = [LicenseFeatures.Acquisition] }, seed), "acquisition-only issuance rejected");
Reject(() => LicenseDocument.Sign(payload with { Features = [LicenseFeatures.TorqueTest] }, seed), "partial issuance rejected");
Reject(() => LicenseDocument.Sign(payload with { Features = [LicenseFeatures.Calibration] }, seed), "calibration-only issuance rejected");
Reject(() => LicenseDocument.Verify(Encoding.UTF8.GetBytes("{\"payload\":\"\",\"payload\":\"\",\"signature\":\"\"}"), keys), "duplicate field");
var permanent = LicenseDocument.Sign(payload with { ExpiresAt = null }, seed);
LicenseDocument.VerifyForMachine(permanent, keys, machine, payload.IssuedAt.AddYears(20));
TrialLicenseChecks.Run(seed, keys, payload);
await LicenseEnforcementChecks.RunAsync(seed, keys, payload);
var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
var vault = SigningKeyVault.Create(password);
var unlocked = SigningKeyVault.Unlock(vault, password);
try
{
    Check(Convert.ToBase64String(new Ed25519PrivateKeyParameters(unlocked).GeneratePublicKey().GetEncoded()) == vault.PublicKey, "vault roundtrip");
    RejectCrypto(() => SigningKeyVault.Unlock(vault, new string('x', 64)), "wrong password");
    RejectCrypto(() => SigningKeyVault.Unlock(vault with { KeyId = "tampered" }, password), "vault metadata tampering");
}
finally { CryptographicOperations.ZeroMemory(unlocked); }
payload = payload with { CustomerName = "测试,客户\"名称\"\r\n第二行" };
var directory = Path.Combine(Path.GetTempPath(), "nl-license-store-" + Guid.NewGuid().ToString("N"));
try
{
    var store = new LicenseIssueStore(directory);
    var saved = store.Issue(payload, seed, keys);
    var installationDirectory = Path.Combine(directory, "client");
    var installed = new InstalledLicenseStore(installationDirectory, keys, Path.Combine(installationDirectory, ".protected"));
    Check(installed.Read(machine, payload.IssuedAt).Status == "trial", "client initially has seven-day trial");
    Check(installed.Import(saved, machine, payload.IssuedAt).Authorized, "client license import");
    Check(new InstalledLicenseStore(installationDirectory, keys, Path.Combine(installationDirectory, ".protected")).Read(machine, payload.IssuedAt).Authorized, "license survives restart");
    Check(installed.Read(machine, payload.ExpiresAt!.Value).Status == "expired", "client expired status");
    Check(installed.Read(null, payload.IssuedAt).Status == "hardware-unavailable", "client hardware absent");
    Check(installed.Read(MachineIdentity.FromSerialNumber("other"), payload.IssuedAt).Status == "hardware-mismatch", "client hardware mismatch");
    Reject(() => installed.Import(saved, machine, payload.ExpiresAt.Value), "expired import rejected");
    Reject(() => installed.Import(Encoding.UTF8.GetBytes("{}"), machine, payload.IssuedAt), "invalid import rejected");
    Check(File.ReadAllBytes(Path.Combine(installationDirectory, "license.lic")).SequenceEqual(saved), "failed import preserves previous valid license file");

    Check(store.Read(payload.LicenseId).SequenceEqual(saved), "exact license recovery");
    Check(store.List().Single().CustomerName == payload.CustomerName, "searchable issuance metadata");
    try { store.Issue(payload, seed, keys); throw new Exception("duplicate license accepted"); }
    catch (InvalidOperationException) { }
    Check(store.Read(payload.LicenseId).SequenceEqual(saved), "duplicate preserves original");
    var backup = Path.Combine(directory, "backup.csv");
    store.Backup(backup);
    Check(File.ReadAllBytes(backup).SequenceEqual(File.ReadAllBytes(Path.Combine(directory, "issuance.csv"))), "CSV snapshot");
    Parallel.For(0, 4, index => new LicenseIssueStore(directory).Issue(payload with { LicenseId = "LIC-CONCURRENT-" + index }, seed, keys));
    Check(store.List().Count == 5, "concurrent CSV issuance");
    Check(store.ListBackups().Count == 5, "every issuance has an automatic backup");
    var fullBackup = store.ListBackups().Single(item => item.Records == 5);
    var recoveryId = "LIC-AFTER-BACKUP";
    store.Issue(payload with { LicenseId = recoveryId }, seed, keys);
    store.RestoreBackup(fullBackup.Name, keys);
    Check(store.List().Count == 5 && store.Read(payload.LicenseId).SequenceEqual(saved), "backup restore verifies original license bytes");
    File.WriteAllText(Path.Combine(directory, "issuance.csv"), "corrupt");
    store.RestoreBackup(fullBackup.Name, keys);
    Check(store.List().Count == 5, "damaged current CSV can be recovered");
    Check(Directory.GetFiles(Path.Combine(directory, "backups"), "pre-restore-*.csv").Length == 2, "pre-restore files preserved");
    var authorityRoot = Path.Combine(directory, "web-authority");
    Directory.CreateDirectory(authorityRoot);
    File.WriteAllBytes(Path.Combine(authorityRoot, "signing-key.encrypted.json"), JsonSerializer.SerializeToUtf8Bytes(vault));
    using (var authority = new LicenseIssuingService(authorityRoot))
    {
        authority.Unlock(password);
        var request = new IssueRequest(Guid.NewGuid().ToString(), "网页客户", machine, [LicenseFeatures.Acquisition], null, null);
        var defaultRequest = JsonSerializer.Deserialize<IssueRequest>(JsonSerializer.Serialize(new { requestId = Guid.NewGuid().ToString(), customerName = "默认期限客户", machineId = machine, unused = true }), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Check(defaultRequest.DurationDays is null, "formal issuance defaults to permanent while unsigned clients receive trial");
        var permanentIssued = authority.Issue(request);
        Check(permanentIssued.ExpiresAt is null && permanentIssued.Features.Order().SequenceEqual(LicenseFeatures.All.Order()), "web permanent unified authorization ignores legacy feature selections");
        Check(authority.Issue(request).LicenseId == permanentIssued.LicenseId && authority.List().Count == 1, "web retry is idempotent");
        try { authority.Issue(request with { CustomerName = "其他客户" }); throw new Exception("request reused for new customer"); }
        catch (ArgumentException) { }
        var replacement = authority.Issue(request with { RequestId = Guid.NewGuid().ToString(), MachineId = MachineIdentity.FromSerialNumber("newcard"), ReplacesLicenseId = permanentIssued.LicenseId });
        Check(replacement.LicenseId != permanentIssued.LicenseId && authority.List().Count == 2, "hardware replacement keeps both records");
        Check(authority.List().Single(row => row.LicenseId == replacement.LicenseId).ReplacesLicenseId == permanentIssued.LicenseId, "hardware replacement persists its original license ID");
        Check(authority.ListBackups().Count == 2, "web signing creates automatic backups");
        Check(authority.Read(permanentIssued.LicenseId).Length > 0, "web archived download");
        Check(authority.Issue(defaultRequest).Features.Length == 3, "web request without feature selection grants all functions");
        authority.Lock();
        try { authority.Issue(request); throw new Exception("locked signing succeeded"); }
        catch (InvalidOperationException) { }
    }
    var legacyDirectory = Path.Combine(directory, "legacy");
    Directory.CreateDirectory(legacyDirectory);
    using (var legacy = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Combine(legacyDirectory, "issuance.sqlite3")))
    {
        legacy.Open();
        using var command = legacy.CreateCommand();
        command.CommandText = "CREATE TABLE licenses(license_id TEXT, customer_name TEXT, machine_id TEXT, key_id TEXT, issued_at TEXT, expires_at TEXT, document BLOB, sha256 TEXT); INSERT INTO licenses VALUES($id,$customer,$machine,$key,$issued,$expires,$document,$sha)";
        command.Parameters.AddWithValue("$id", payload.LicenseId);
        command.Parameters.AddWithValue("$customer", payload.CustomerName);
        command.Parameters.AddWithValue("$machine", payload.MachineId);
        command.Parameters.AddWithValue("$key", payload.KeyId);
        command.Parameters.AddWithValue("$issued", payload.IssuedAt.ToString("O"));
        command.Parameters.AddWithValue("$expires", payload.ExpiresAt!.Value.ToString("O"));
        command.Parameters.AddWithValue("$document", saved);
        command.Parameters.AddWithValue("$sha", Convert.ToHexString(SHA256.HashData(saved)));
        command.ExecuteNonQuery();
    }
    var migrated = new LicenseIssueStore(legacyDirectory);
    Check(migrated.Read(payload.LicenseId).SequenceEqual(saved), "legacy document migration");
    Check(migrated.List().Single().CustomerName == payload.CustomerName, "legacy quoted customer migration");
    Check(new LicenseIssueStore(legacyDirectory).List().Count == 1, "migration is idempotent");


}
finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
using (var sqlite = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:"))
{
    sqlite.Open(); using var version = sqlite.CreateCommand(); version.CommandText = "select sqlite_version()";
    var nativeVersion = (string)version.ExecuteScalar()!;
    Check(Version.Parse(nativeVersion) >= new Version(3, 50, 2), "native SQLite patch level");
    Console.WriteLine("Native SQLite " + nativeVersion);
}
Console.WriteLine("License, encrypted vault, issuance records and backup checks passed.");
static void RejectCrypto(Action action, string name)
{
    try { action(); }
    catch (CryptographicException) { return; }
    throw new Exception("Expected rejection: " + name);
}
static void Check(bool condition, string name) { if (!condition) throw new Exception(name); }
static void Reject(Action action, string name)
{
    try { action(); }
    catch (Exception error) when (error is FormatException or System.Text.Json.JsonException) { return; }
    throw new Exception("Expected rejection: " + name);
}
