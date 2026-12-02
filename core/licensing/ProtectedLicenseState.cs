using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nl.Torque.Licensing;

internal sealed record LicenseUsageState(int Version, string ProductId, string MachineId, DateTimeOffset StartedAt,
    DateTimeOffset LastSeenAt, bool SignedLicenseInstalled, bool TrialExpired);
internal sealed record LicenseUsageObservation(LicenseUsageState State, DateTimeOffset EffectiveNow, bool ClockRolledBack, string? Warning);

// Keep protected state inside the portable installation; JSON mirrors retain their validation.
internal sealed class ProtectedLicenseState
{
    private static readonly JsonSerializerOptions JsonOptions = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private readonly string dataDirectory;
    private readonly string root;
    private readonly byte[] entropy;
    private sealed record Envelope(string Payload, string Mac);
    private sealed record LegacyState(int Version, string ProductId, string MachineId, DateTimeOffset StartedAt,
        DateTimeOffset LastSeenAt, bool SignedLicenseInstalled, bool TrialExpired = false);

    internal ProtectedLicenseState(string dataDirectory, string? protectionDirectory)
    {
        this.dataDirectory = Path.GetFullPath(dataDirectory);
        // Keep the production anchor stable when the ordinary data directory changes.
        var scope = MachineIdentity.ProductId;
        entropy = Encoding.UTF8.GetBytes("NL-Torque-V4-License-State-v2:" + scope);
        root = Path.GetFullPath(protectionDirectory ?? Path.Combine(this.dataDirectory, "runtime", "license-state"));
        if (protectionDirectory is null && !Directory.Exists(root))
        {
            var previous = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NL-LicenseProtection", "TorqueV4", scope);
            Nl.Torque.Services.PortableData.CopyDirectory(previous, root);
        }
    }

    internal LicenseUsageObservation Observe(string machineId, DateTimeOffset now, bool signedUse, DateTimeOffset? deadline, bool trial)
    {
        using var gate = Lock();
        if (!Directory.Exists(root)) Initialize(machineId, now, trial);
        var key = ReadKey();
        try
        {
            var state = Load(key);
            if (trial && state.MachineId != machineId && !state.SignedLicenseInstalled)
                return new(state, state.LastSeenAt, false, null);
            var backwards = now.AddMinutes(1) < state.LastSeenAt;
            var effective = now > state.LastSeenAt ? now : state.LastSeenAt;
            var changed = state with
            {
                SignedLicenseInstalled = state.SignedLicenseInstalled || signedUse,
                TrialExpired = state.TrialExpired || effective >= state.StartedAt.AddDays(7)
            };
            if (!backwards && (now >= state.LastSeenAt.AddMinutes(1) ||
                (deadline.HasValue && now >= deadline && state.LastSeenAt < deadline)))
                changed = changed with { LastSeenAt = now.ToUniversalTime() };
            if (changed != state) Save(changed, key);
            string? warning = null;
            try { Mirror(changed, key); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { warning = "试用记录镜像未能更新，受保护记录已保留。"; }
            return new(changed, effective, backwards, warning);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private FileStream Lock()
    {
        var parent = Path.GetDirectoryName(root)!;
        Directory.CreateDirectory(parent);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var wait = Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(root + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (wait.Elapsed < TimeSpan.FromSeconds(5)) { Thread.Sleep(25); }
        }
    }

    private void Initialize(string machineId, DateTimeOffset now, bool trial)
    {
        var state = new LicenseUsageState(2, MachineIdentity.ProductId, machineId, now.ToUniversalTime(), now.ToUniversalTime(), false, false);
        var legacy = ReadLegacy(trial);
        if (legacy is not null) state = state with { MachineId = legacy.MachineId, StartedAt = legacy.StartedAt,
            LastSeenAt = legacy.LastSeenAt > now ? legacy.LastSeenAt : now.ToUniversalTime(),
            SignedLicenseInstalled = legacy.SignedLicenseInstalled, TrialExpired = legacy.TrialExpired };
        var temporary = root + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            Directory.CreateDirectory(temporary);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var protectedKey = OperatingSystem.IsWindows() ? ProtectedData.Protect(key, entropy, DataProtectionScope.CurrentUser) : key;
            WritePrivate(Path.Combine(temporary, "state.key"), protectedKey);
            var bytes = Encode(state, key);
            WritePrivate(Path.Combine(temporary, "state.json"), bytes);
            WritePrivate(Path.Combine(temporary, "state.backup.json"), bytes);
            Directory.Move(temporary, root);
        }
        finally { CryptographicOperations.ZeroMemory(key); if (Directory.Exists(temporary)) Directory.Delete(temporary, true); }
    }

    private LegacyState? ReadLegacy(bool required)
    {
        var states = new List<LegacyState>();
        var invalid = false;
        foreach (var name in new[] { "trial-state.json", "trial-state.backup.json" })
        {
            var file = Path.Combine(dataDirectory, name);
            if (!File.Exists(file)) continue;
            try
            {
                if (new FileInfo(file).Length > 4096) throw new FormatException("旧试用记录大小无效。");
                var state = JsonSerializer.Deserialize<LegacyState>(File.ReadAllBytes(file), JsonOptions) ?? throw new FormatException("旧试用记录为空。");
                Validate(new(2, state.ProductId, state.MachineId, state.StartedAt, state.LastSeenAt, state.SignedLicenseInstalled, state.TrialExpired));
                if (state.Version != 1) throw new FormatException("试用保护记录丢失，请恢复备份或导入正式许可证。");
                states.Add(state);
            }
            catch (Exception error) when (error is JsonException or FormatException) { invalid = true; }
        }
        if (states.Count == 0)
        {
            if (required && invalid) throw new FormatException("旧试用记录损坏或授权保护记录丢失，请恢复备份或导入正式许可证。");
            return null;
        }
        var first = states.MinBy(state => state.StartedAt)!;
        if (states.Any(state => state.MachineId != first.MachineId)) throw new FormatException("旧试用记录绑定冲突。");
        return first with { LastSeenAt = states.Max(state => state.LastSeenAt),
            SignedLicenseInstalled = states.Any(state => state.SignedLicenseInstalled), TrialExpired = states.Any(state => state.TrialExpired) };
    }

    private byte[] ReadKey()
    {
        var path = Path.Combine(root, "state.key");
        if (!File.Exists(path) || new FileInfo(path).Length > 8192) throw new FormatException("授权保护密钥缺失或损坏。");
        var stored = File.ReadAllBytes(path);
        var key = OperatingSystem.IsWindows() ? ProtectedData.Unprotect(stored, entropy, DataProtectionScope.CurrentUser) : stored;
        if (key.Length != 32) throw new FormatException("授权保护密钥无效。");
        return key;
    }

    private LicenseUsageState Load(byte[] key)
    {
        var states = new List<LicenseUsageState>();
        var repair = false;
        foreach (var name in new[] { "state.json", "state.backup.json" })
        {
            try
            {
                var file = Path.Combine(root, name);
                if (!File.Exists(file) || new FileInfo(file).Length > 16384) throw new FormatException("授权保护记录缺失。");
                states.Add(Decode(File.ReadAllBytes(file), key));
            }
            catch (Exception error) when (error is FormatException or JsonException or CryptographicException) { repair = true; }
        }
        if (states.Count == 0) throw new FormatException("授权保护记录校验失败，请恢复备份。");
        var state = states[0];
        if (states.Any(s => s.MachineId != state.MachineId || s.StartedAt != state.StartedAt)) throw new FormatException("授权保护记录与备份不一致。");
        state = state with { LastSeenAt = states.Max(s => s.LastSeenAt), SignedLicenseInstalled = states.Any(s => s.SignedLicenseInstalled), TrialExpired = states.Any(s => s.TrialExpired) };
        if (repair || states.Any(s => s != state)) Save(state, key);
        return state;
    }

    private static LicenseUsageState Decode(byte[] bytes, byte[] key)
    {
        var envelope = JsonSerializer.Deserialize<Envelope>(bytes, JsonOptions) ?? throw new FormatException("授权保护记录为空。");
        if (string.IsNullOrEmpty(envelope.Payload) || string.IsNullOrEmpty(envelope.Mac)) throw new FormatException("授权保护记录缺少校验字段。");
        var payload = Convert.FromBase64String(envelope.Payload);
        if (!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(key, payload), Convert.FromBase64String(envelope.Mac)))
            throw new CryptographicException("授权保护记录已被修改。");
        var state = JsonSerializer.Deserialize<LicenseUsageState>(payload, JsonOptions) ?? throw new FormatException("授权保护内容为空。");
        Validate(state);
        return state;
    }
    private static void Validate(LicenseUsageState state)
    {
        if (state.Version != 2 || state.ProductId != MachineIdentity.ProductId ||
            !MachineIdentity.TryNormalize(state.MachineId, out var normalized) || normalized != state.MachineId ||
            state.StartedAt == default || state.StartedAt.Offset != TimeSpan.Zero || state.StartedAt.Year > 9990 ||
            state.LastSeenAt.Offset != TimeSpan.Zero || state.LastSeenAt < state.StartedAt)
            throw new FormatException("授权保护内容无效。");
    }
    private static byte[] Encode(LicenseUsageState state, byte[] key)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(state);
        return JsonSerializer.SerializeToUtf8Bytes(new Envelope(Convert.ToBase64String(payload), Convert.ToBase64String(HMACSHA256.HashData(key, payload))));
    }
    private void Save(LicenseUsageState state, byte[] key)
    {
        var bytes = Encode(state, key);
        Replace(Path.Combine(root, "state.backup.json"), bytes);
        Replace(Path.Combine(root, "state.json"), bytes);
    }
    private void Mirror(LicenseUsageState state, byte[] key)
    {
        Directory.CreateDirectory(dataDirectory);
        var bytes = Encode(state, key);
        foreach (var name in new[] { "trial-state.backup.json", "trial-state.json" })
        {
            var file = Path.Combine(dataDirectory, name);
            if (File.Exists(file) && new FileInfo(file).Length == bytes.Length && File.ReadAllBytes(file).SequenceEqual(bytes)) continue;
            Replace(file, bytes);
        }
    }
    private static void Replace(string path, byte[] bytes)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { WritePrivate(temporary, bytes); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private static void WritePrivate(string path, byte[] bytes)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(path, options); stream.Write(bytes); stream.Flush(true);
    }
}
