using System.Security.Cryptography;
using System.Text.Json;
using Nl.Torque.Services;

// v3 has a separate account directory; never seed the v2 store.
public sealed class LoginService
{
    private readonly UserAccounts accounts = new();
    private readonly object gate = new();
    private readonly Dictionary<string, (string Name, string Role, DateTimeOffset Expires)> sessions = new();
    private bool available;
    private readonly string? directory;

    public LoginService()
    {
        directory = Environment.GetEnvironmentVariable("NL_V3_USERS_DIR");
        if (string.IsNullOrWhiteSpace(directory)) directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NL", "TorqueV4", "accounts");
        directory = Path.GetFullPath(directory);
        var file = Path.Combine(directory, "users.json");
        var marker = file + ".initialized";
        if (!File.Exists(file) && !File.Exists(marker) && !File.Exists(file + ".bak"))
        {
            try
            {
                Directory.CreateDirectory(directory);
                var salt = RandomNumberGenerator.GetBytes(16);
                var hash = Rfc2898DeriveBytes.Pbkdf2("123", salt, 600_000, HashAlgorithmName.SHA256, 32);
                using (var stream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None)) stream.Flush(true);
                using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, new { Version = 1, Users = new[] { new { Id = Guid.NewGuid(), Name = "nl", Role = 1, Salt = Convert.ToBase64String(salt), Hash = Convert.ToBase64String(hash) } } });
                    stream.Flush(true);
                }
            }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }
        }
        // Incomplete stores fail closed and are never reseeded.
        if (!File.Exists(file) || !File.Exists(marker)) return;
        accounts.Initialize(directory);
        available = accounts.LoadError is null;
    }
    public void Create(string? token, string name, string password, string role, string adminPassword)
    {
        lock (gate)
        {
            if (directory is null) throw new InvalidOperationException("请先配置独立的 v3 账号目录。");
            if (!available)
            {
                var file = Path.Combine(directory, "users.json");
                var marker = file + ".initialized";
                if (File.Exists(file) || File.Exists(marker) || File.Exists(file + ".bak"))
                    throw new InvalidOperationException("账号文件不完整或不可用，请先恢复，不会重新创建。 ");
                name = name.Trim();
                if (name.Length is < 2 or > 32 || name.Any(c => !char.IsLetterOrDigit(c) && c is not '_' and not '-' and not '.'))
                    throw new ArgumentException("用户名须为2–32位字母、数字、中文、下划线、短横线或点。");
                if (password.Length is < 6 or > 128 || string.IsNullOrWhiteSpace(password))
                    throw new ArgumentException("密码须为6–128位，不能全部为空白。");
                Directory.CreateDirectory(directory);
                var salt = RandomNumberGenerator.GetBytes(16);
                var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, 600_000, HashAlgorithmName.SHA256, 32);
                // Marker first: interrupted setup fails closed, never reseeds.
                using (var stream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None)) stream.Flush(true);
                using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, new { Version = 1, Users = new[] { new { Id = Guid.NewGuid(), Name = name, Role = 1, Salt = Convert.ToBase64String(salt), Hash = Convert.ToBase64String(hash) } } });
                    stream.Flush(true);
                }
                accounts.Initialize(directory);
                if (accounts.LoadError is not null) throw new InvalidOperationException(accounts.LoadError);
                available = true;
                return;
            }
            var session = RequireSession(token);
            if (session.Role != "工程师") throw new UnauthorizedAccessException("新增用户需要工程师权限。");
            accounts.Login(session.Name, adminPassword);
            try
            {
                var parsed = role switch { "操作员" => UserRole.Operator, "工程师" => UserRole.Engineer, _ => throw new ArgumentException("请选择登录权限。") };
                accounts.SaveUser(null, name, parsed, password);
            }
            finally { accounts.Logout(); }
        }
    }
    public object ListUsers(string? token, string adminPassword)
    {
        lock (gate) { var session=RequireSession(token); if(session.Role!="工程师") throw new UnauthorizedAccessException("需要工程师权限。"); accounts.Login(session.Name,adminPassword); try { return accounts.ListUsers().Select(u => new { id=u.Id, name=u.Name, role=u.RoleName }).ToArray(); } finally { accounts.Logout(); } }
    }
    public void ManageUser(string? token, string adminPassword, Guid id, string? name, string? role, string password, bool delete)
    {
        lock(gate) { var session=RequireSession(token); if(session.Role!="工程师") throw new UnauthorizedAccessException("需要工程师权限。"); accounts.Login(session.Name,adminPassword); try {
            if(delete) accounts.DeleteUser(id); else { var parsed=role switch { "工程师"=>UserRole.Engineer, "操作员"=>UserRole.Operator, _=>throw new ArgumentException("请选择登录权限。") }; accounts.SaveUser(id,name??"",parsed,password); }
            sessions.Clear();
        } finally { accounts.Logout(); } }
    }
    public void ChangePassword(string? token, string oldPassword, string newPassword)
    {
        lock (gate)
        {
            var session = RequireSession(token);
            accounts.Login(session.Name, oldPassword);
            try { accounts.ChangeOwnPassword(oldPassword, newPassword); sessions.Clear(); }
            finally { accounts.Logout(); }
        }
    }
    private (string Name, string Role, DateTimeOffset Expires) RequireSession(string? token)
    {
        if (token is null || !sessions.TryGetValue(token, out var session) || session.Expires <= DateTimeOffset.UtcNow)
            throw new UnauthorizedAccessException("请先登录。");
        return session;
    }
    public object? Authenticate(string name, string password, out string? token)
    {
        lock (gate)
        {
            token = null;
            if (!available) throw new InvalidOperationException("账号数据尚未配置，请联系管理员。 ");
            accounts.Login(name, password);
            var identity = accounts.Current!;
            token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            sessions[token] = (identity.Name, identity.RoleName, DateTimeOffset.UtcNow.AddHours(8));
            accounts.Logout();
            return new { name = identity.Name, role = identity.RoleName };
        }
    }
    public object? Current(string? token)
    {
        lock (gate)
        {
            if (token is null || !sessions.TryGetValue(token, out var s)) return null;
            if (s.Expires <= DateTimeOffset.UtcNow) { sessions.Remove(token); return null; }
            return new { name = s.Name, role = s.Role };
        }
    }
    public bool IsEngineer(string? token)
    {
        lock (gate)
        {
            return token is not null && sessions.TryGetValue(token, out var session) &&
                session.Expires > DateTimeOffset.UtcNow && session.Role == "工程师";
        }
    }
    public void Logout(string? token) { lock (gate) { if (token is not null) sessions.Remove(token); } }
}
