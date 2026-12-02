using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.VisualBasic.FileIO;
using Nl.Torque.Licensing;

namespace Nl.Torque.LicenseAuthority;

public sealed class LicenseIssueStore
{
    private static readonly string[] Header = ["授权编号", "客户名称", "机器码", "密钥编号", "签发时间UTC", "到期时间UTC", "授权功能", "许可证文件名", "SHA256", "许可证Base64", "原授权编号"];
    private readonly string directory;
    private readonly string csvPath;

    public LicenseIssueStore(string directory)
    {
        this.directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(this.directory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(this.directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        csvPath = Path.Combine(this.directory, "issuance.csv");
        using var gate = Lock();
        if (!File.Exists(csvPath)) WriteRows(ReadLegacyDatabase());
    }

    // The CSV contains the exact signed document as Base64, so a single atomic replacement
    // commits metadata and the recoverable .lic bytes together.
    public byte[] Issue(LicensePayload payload, ReadOnlySpan<byte> seed, IReadOnlyDictionary<string, byte[]> keys, string? replacesLicenseId = null)
    {
        var document = LicenseDocument.Sign(payload, seed);
        var verified = LicenseDocument.Verify(document, keys);
        using var gate = Lock();
        var rows = ReadRows();
        if (rows.Any(row => row[0] == verified.LicenseId)) throw new InvalidOperationException("授权编号已存在。");
        if (!string.IsNullOrEmpty(replacesLicenseId))
        {
            var parent = rows.SingleOrDefault(row => row[0] == replacesLicenseId) ?? throw new ArgumentException("原授权记录不存在。");
            if (parent[2] == verified.MachineId) throw new ArgumentException("换卡重签必须使用新机器码。");
        }
        rows.Add([verified.LicenseId, verified.CustomerName, verified.MachineId, verified.KeyId,
            verified.IssuedAt.ToString("O"), verified.ExpiresAt?.ToString("O") ?? "", string.Join("|", verified.Features),
            verified.LicenseId + ".lic", Convert.ToHexString(SHA256.HashData(document)), Convert.ToBase64String(document), replacesLicenseId ?? ""]);
        WriteRows(rows);
        AutoBackupUnlocked();
        return document;
    }

    public IReadOnlyList<LicenseIssueSummary> List()
    {
        using var gate = Lock();
        return ReadRows().Select(row => new LicenseIssueSummary(row[0], row[1], row[2], row[3], row[4],
            string.IsNullOrEmpty(row[5]) ? null : row[5], row[6].Split('|', StringSplitOptions.RemoveEmptyEntries), string.IsNullOrEmpty(row[10]) ? null : row[10])).OrderByDescending(row => row.IssuedAt, StringComparer.Ordinal).ToArray();
    }

    public byte[] Read(string licenseId)
    {
        using var gate = Lock();
        var row = ReadRows().SingleOrDefault(row => row[0] == licenseId) ?? throw new KeyNotFoundException("授权编号不存在。");
        var bytes = Convert.FromBase64String(row[9]);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != row[8]) throw new InvalidDataException("签发记录的文件校验失败。");
        return bytes;
    }

    public void Backup(string path)
    {
        using var gate = Lock();
        _ = ReadRows();
        PrivateFiles.WriteNew(path, File.ReadAllBytes(csvPath));
    }

    public byte[] ReadCsv()
    {
        using var gate = Lock();
        _ = ReadRows();
        return File.ReadAllBytes(csvPath);
    }

    public void EnsureAutomaticBackup()
    {
        using var gate = Lock();
        AutoBackupUnlocked();
    }
    private string BackupDirectory => Path.Combine(directory, "backups");
    private void AutoBackupUnlocked()
    {
        var bytes = File.ReadAllBytes(csvPath);
        var path = Path.Combine(BackupDirectory, "issuance-" + Convert.ToHexString(SHA256.HashData(bytes)) + ".csv");
        if (File.Exists(path))
        {
            if (!File.ReadAllBytes(path).SequenceEqual(bytes)) throw new InvalidDataException("现有自动备份校验失败。");
            return;
        }
        try { PrivateFiles.WriteNew(path, bytes); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { throw new IOException("签发记录已保存，自动备份失败。请检查备份目录后重试，或从记录重新下载许可证。", error); }
    }
    public IReadOnlyList<LicenseBackupInfo> ListBackups()
    {
        using var gate = Lock();
        if (!Directory.Exists(BackupDirectory)) return [];
        var result = new List<LicenseBackupInfo>();
        foreach (var file in Directory.EnumerateFiles(BackupDirectory, "issuance-*.csv"))
        {
            try
            {
                VerifyBackupName(Path.GetFileName(file));
                var rows = ReadRows(file);
                result.Add(new(Path.GetFileName(file), File.GetLastWriteTimeUtc(file), rows.Count));
            }
            catch (Exception error) when (error is ArgumentException or FormatException or InvalidDataException or Microsoft.VisualBasic.FileIO.MalformedLineException) { }
        }
        return result.OrderByDescending(item => item.SavedAt).ToArray();
    }
    public void RestoreBackup(string name, IReadOnlyDictionary<string, byte[]> keys)
    {
        using var gate = Lock();
        var source = VerifyBackupName(name);
        var rows = ReadRows(source);
        var ids = rows.Select(row => row[0]).ToHashSet(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var bytes = Convert.FromBase64String(row[9]);
            var license = LicenseDocument.Verify(bytes, keys);
            if (Convert.ToHexString(SHA256.HashData(bytes)) != row[8] || license.LicenseId != row[0] ||
                license.CustomerName != row[1] || license.MachineId != row[2] || license.KeyId != row[3] ||
                license.IssuedAt != DateTimeOffset.Parse(row[4], System.Globalization.CultureInfo.InvariantCulture) ||
                license.ExpiresAt != (string.IsNullOrEmpty(row[5]) ? (DateTimeOffset?)null : DateTimeOffset.Parse(row[5], System.Globalization.CultureInfo.InvariantCulture)) ||
                (row[6].Length > 0 && !license.Features.Order().SequenceEqual(row[6].Split('|').Order())) ||
                row[7] != license.LicenseId + ".lic" || (row[10].Length > 0 && !ids.Contains(row[10])))
                throw new InvalidDataException("备份中的授权信息与签名文件不一致。");
        }
        // Keep the pre-restore bytes even when the current CSV is damaged.
        if (File.Exists(csvPath)) PrivateFiles.WriteNew(Path.Combine(BackupDirectory, "pre-restore-" + Guid.NewGuid().ToString("N") + ".csv"), File.ReadAllBytes(csvPath));
        WriteRows(rows);
        AutoBackupUnlocked();
    }
    private string VerifyBackupName(string name)
    {
        if (name.Length != 77 || !name.StartsWith("issuance-", StringComparison.Ordinal) || !name.EndsWith(".csv", StringComparison.Ordinal) ||
            name.AsSpan(9, 64).ContainsAnyExcept("0123456789ABCDEF")) throw new ArgumentException("备份名称无效。");
        var path = Path.Combine(BackupDirectory, name);
        if (!File.Exists(path) || Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) != name.Substring(9, 64))
            throw new InvalidDataException("备份文件校验失败。");
        return path;
    }

    private FileStream Lock()
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(Path.Combine(directory, "issuance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (elapsed.Elapsed < TimeSpan.FromSeconds(5)) { Thread.Sleep(50); }
        }
    }

    private List<string[]> ReadRows(string? source = null)
    {
        try { return ParseRows(source); }
        catch (Microsoft.VisualBasic.FileIO.MalformedLineException error)
        { throw new InvalidDataException("CSV 签发记录格式损坏，请从备份恢复。", error); }
    }
    private List<string[]> ParseRows(string? source)
    {
        using var parser = new TextFieldParser(source ?? csvPath, new UTF8Encoding(false, true))
        {
            TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false
        };
        parser.SetDelimiters(",");
        var header = parser.ReadFields() ?? [];
        var legacy = header.SequenceEqual(Header.Take(10));
        if (!legacy && !header.SequenceEqual(Header)) throw new InvalidDataException("CSV 签发记录表头无效。");
        var rows = new List<string[]>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (!parser.EndOfData)
        {
            var row = parser.ReadFields()!;
            if (legacy && row.Length == 10) row = [..row, ""];
            if (row.Length != Header.Length || string.IsNullOrWhiteSpace(row[0]) || !ids.Add(row[0]))
                throw new InvalidDataException("CSV 签发记录列数或授权编号无效。");
            rows.Add(row);
        }
        return rows;
    }

    private void WriteRows(IEnumerable<string[]> rows)
    {
        static string Quote(string field) => "\"" + field.Replace("\"", "\"\"") + "\"";
        var csv = new StringBuilder();
        csv.AppendLine(string.Join(",", Header.Select(Quote)));
        foreach (var row in rows) csv.AppendLine(string.Join(",", row.Select(Quote)));
        // UTF-8 BOM helps Windows Excel recognize Chinese headers and customer names.
        var encoding = new UTF8Encoding(true);
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(csv.ToString())).ToArray();
        var temporary = csvPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            PrivateFiles.WriteNew(temporary, bytes);
            File.Move(temporary, csvPath, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private List<string[]> ReadLegacyDatabase()
    {
        var path = Path.Combine(directory, "issuance.sqlite3");
        var rows = new List<string[]>();
        if (!File.Exists(path)) return rows;
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT license_id, customer_name, machine_id, key_id, issued_at, expires_at, document, sha256 FROM licenses ORDER BY issued_at, license_id";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var document = (byte[])reader[6];
            if (Convert.ToHexString(SHA256.HashData(document)) != reader.GetString(7))
                throw new InvalidDataException("旧签发记录的文件校验失败。");
            using var envelope = JsonDocument.Parse(document);
            using var payload = JsonDocument.Parse(Convert.FromBase64String(envelope.RootElement.GetProperty("payload").GetString()!));
            var features = string.Join("|", payload.RootElement.GetProperty("features").EnumerateArray().Select(item => item.GetString()));
            rows.Add([reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.IsDBNull(5) ? "" : reader.GetString(5), features, reader.GetString(0) + ".lic", reader.GetString(7), Convert.ToBase64String(document), ""]);
        }
        return rows;
    }
}

public sealed record LicenseIssueSummary(string LicenseId, string CustomerName, string MachineId, string KeyId, string IssuedAt, string? ExpiresAt, string[] Features, string? ReplacesLicenseId = null);

public sealed record LicenseBackupInfo(string Name, DateTimeOffset SavedAt, int Records);
