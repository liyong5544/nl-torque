using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Nl.Torque.Services;

internal enum UserRole { Operator, Engineer }
internal sealed record UserIdentity(Guid Id, string Name, UserRole Role)
{
    public string RoleName => Role == UserRole.Engineer ? "工程师" : "操作员";
}

// Local application permissions, not an OS security boundary. No network or measurement DB changes.
internal sealed class UserAccounts
{
    private const int Iterations = 600_000;
    private sealed record StoredUser(Guid Id, string Name, UserRole Role, string Salt, string Hash)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public UserIdentity Identity => new(Id, Name, Role);
    }
    private sealed record Document(int Version, List<StoredUser> Users);
    private List<StoredUser> _users = [];
    private string? _path;
    private int _failures;
    private long _retryAfter;
    public string? LoadError { get; private set; }
    public UserIdentity? Current { get; private set; }
    public bool IsEngineer => LoadError == null && Current?.Role == UserRole.Engineer;
    public event Action? Changed;

    public void Initialize(string directory)
    {
        if (_path != null) return;
        _path = Path.Combine(directory, "users.json");
        try
        {
            Directory.CreateDirectory(directory);
            var marker = _path + ".initialized";
            if (!File.Exists(_path))
            {
                if (File.Exists(marker) || File.Exists(_path + ".bak"))
                    throw new InvalidDataException("账号文件缺失，请恢复账号备份；不会重新启用默认密码。");
                // Mark before seeding: a failed first write must fail closed, not reseed silently.
                using (var stream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write)) stream.Flush(true);
                Persist([WithPassword(new StoredUser(Guid.NewGuid(), "nl", UserRole.Engineer, "", ""), "nl123")]);
            }
            else
            {
                if (new FileInfo(_path).Length > 2_000_000) throw new InvalidDataException("账号文件过大。");
                var document = JsonSerializer.Deserialize<Document>(File.ReadAllText(_path));
                if (document is not { Version: 1, Users: { } }) throw new InvalidDataException("账号文件格式不正确。");
                Validate(document.Users);
                _users = document.Users;
                if (!File.Exists(marker)) File.WriteAllText(marker, "1");
            }
        }
        catch (Exception error) { _users = []; Current = null; LoadError = "账号不可用：" + error.Message; }
    }

    public void Login(string name, string password)
    {
        EnsureReady();
        if (Environment.TickCount64 < _retryAfter) throw new InvalidOperationException("登录失败次数过多，请30秒后重试。");
        if (password.Length > 128) throw new ArgumentException("用户名或密码不正确。");
        var user = _users.FirstOrDefault(u => string.Equals(u.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!Verify(user, password))
        {
            if (++_failures >= 5) { _retryAfter = Environment.TickCount64 + 30_000; _failures = 0; }
            throw new UnauthorizedAccessException("用户名或密码不正确。");
        }
        _failures = 0; _retryAfter = 0;
        Current = user!.Identity;
        Changed?.Invoke();
    }

    public void Logout() { Current = null; Changed?.Invoke(); }
    public void RequireEngineer()
    {
        if (!IsEngineer) throw new UnauthorizedAccessException("此功能需要工程师权限，请返回首页登录工程师账号。");
    }
    public IReadOnlyList<UserIdentity> ListUsers()
    {
        RequireEngineer();
        return _users.Select(u => u.Identity).OrderBy(u => u.Name).ToArray();
    }

    public void SaveUser(Guid? id, string name, UserRole role, string password)
    {
        RequireEngineer(); EnsureReady();
        name = name.Trim(); ValidateName(name);
        if (!Enum.IsDefined(role)) throw new ArgumentException("请选择操作员或工程师。");
        var original = id == null ? null : (_users.SingleOrDefault(u => u.Id == id)
            ?? throw new ArgumentException("用户不存在。"));
        if (_users.Any(u => u.Id != id && string.Equals(u.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("用户名已存在。");
        var edited = original == null ? new StoredUser(Guid.NewGuid(), name, role, "", "")
            : original with { Name = name, Role = role };
        if (original == null || password.Length != 0)
        { ValidatePassword(password); edited = WithPassword(edited, password); }
        var next = _users.Where(u => u.Id != id).Append(edited).ToList();
        Persist(next);
        if (Current?.Id == edited.Id) Current = edited.Identity;
        Changed?.Invoke();
    }

    public void DeleteUser(Guid id)
    {
        RequireEngineer(); EnsureReady();
        if (Current?.Id == id) throw new InvalidOperationException("不能删除当前登录账号。");
        if (!_users.Any(u => u.Id == id)) throw new ArgumentException("用户不存在。");
        Persist(_users.Where(u => u.Id != id).ToList());
        Changed?.Invoke();
    }

    public void ChangeOwnPassword(string currentPassword, string newPassword)
    {
        EnsureReady();
        var user = _users.SingleOrDefault(u => u.Id == Current?.Id)
            ?? throw new UnauthorizedAccessException("请先登录。");
        if (currentPassword.Length > 128 || !Verify(user, currentPassword))
            throw new UnauthorizedAccessException("当前密码不正确。");
        ValidatePassword(newPassword);
        Persist(_users.Select(u => u.Id == user.Id ? WithPassword(u, newPassword) : u).ToList());
        Changed?.Invoke();
    }

    private void EnsureReady()
    {
        if (_path == null || LoadError != null) throw new InvalidOperationException(LoadError ?? "账号尚未初始化。");
    }
    private static void ValidateName(string name)
    {
        if (name.Length is < 2 or > 32 || name.Any(c => !char.IsLetterOrDigit(c) && c is not '_' and not '-' and not '.'))
            throw new ArgumentException("用户名须为2–32位字母、数字、中文、下划线、短横线或点。");
    }
    private static void ValidatePassword(string password)
    {
        if (password.Length is < 6 or > 128 || string.IsNullOrWhiteSpace(password))
            throw new ArgumentException("新密码须为6–128位，不能全部为空白。");
    }
    private static void Validate(List<StoredUser> users)
    {
        if (users.Count is < 1 or > 1000 || !users.Any(u => u.Role == UserRole.Engineer))
            throw new InvalidOperationException("必须保留至少一个工程师账号；用户数量不能超过1000。");
        var ids = new HashSet<Guid>(); var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var user in users)
        {
            ValidateName(user.Name);
            if (user.Id == Guid.Empty || !ids.Add(user.Id) || !names.Add(user.Name) || !Enum.IsDefined(user.Role) ||
                Convert.FromBase64String(user.Salt).Length != 16 || Convert.FromBase64String(user.Hash).Length != 32)
                throw new InvalidDataException("账号文件内容不正确。");
        }
    }
    private static StoredUser WithPassword(StoredUser user, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return user with { Salt = Convert.ToBase64String(salt), Hash = Convert.ToBase64String(hash) };
    }
    private static bool Verify(StoredUser? user, string password)
    {
        // Unknown accounts incur the same password derivation cost.
        var salt = user == null ? new byte[16] : Convert.FromBase64String(user.Salt);
        var expected = user == null ? new byte[32] : Convert.FromBase64String(user.Hash);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(actual, expected) && user != null;
    }
    private void Persist(List<StoredUser> users)
    {
        Validate(users);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(stream, new Document(1, users)); stream.Flush(true); }
            if (File.Exists(_path)) File.Replace(temporary, _path!, _path + ".bak");
            else File.Move(temporary, _path!);
            _users = users;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
