using System.Text.RegularExpressions;
using Nl.Torque.Services;

public static class ToolImages
{
    private static readonly Regex SafeName = new(@"^[0-9a-f]{32}\.(png|jpg)$", RegexOptions.CultureInvariant);
    private static string? LegacyWebRoot()
    {
        var configured = Environment.GetEnvironmentVariable("NL_V3_WEB_ROOT");
        if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (var dir = new DirectoryInfo(Path.GetFullPath(start)); dir is not null; dir = dir.Parent)
            {
                foreach (var root in new[] { Path.Combine(dir.FullName, "web"), Path.Combine(dir.FullName, "nl_project_v4", "web") })
                    if (File.Exists(Path.Combine(root, "index.html"))) return root;
            }
        }
        return null;
    }
    private static string DirectoryPath(string dataDirectory) =>
        Path.Combine(Path.GetFullPath(dataDirectory), "settings", "images");

    public static readonly string[] DefaultNames = ["digital_wrench.png", "kata_wrench.png", "electric_wrench.png", "hydraulic_pulse_wrench.png"];
    public static void EnsureDefaults(string dataDirectory)
    {
        var web = LegacyWebRoot();
        if (web is null) return;
        Directory.CreateDirectory(DirectoryPath(dataDirectory));
        foreach (var name in DefaultNames)
        {
            var source = Path.Combine(web, "assets", "tools", name);
            var target = Path.Combine(DirectoryPath(dataDirectory), name);
            if (!File.Exists(target) && File.Exists(source)) File.Copy(source, target, false);
        }
    }
    public static string DefaultPathFor(string name, string dataDirectory)
    {
        if (!DefaultNames.Contains(name)) throw new ArgumentException("默认图片名称无效。");
        EnsureDefaults(dataDirectory);
        return Path.Combine(DirectoryPath(dataDirectory), name);
    }

    internal static string? LegacyPathFor(string? name)
    {
        if (name is null || !SafeName.IsMatch(name)) return null;
        var configured = Environment.GetEnvironmentVariable("NL_V4_LEGACY_UPLOADS_DIR") ?? Environment.GetEnvironmentVariable("NL_V3_UPLOADS_DIR");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var candidate = Path.Combine(Path.GetFullPath(configured), name);
            if (File.Exists(candidate)) return candidate;
        }
        return LegacyWebRoot() is { } root ? Path.Combine(root, "assets", "tool-uploads", name) : null;
    }

    public static string Save(string encoded, string dataDirectory)
    {
        if (string.IsNullOrEmpty(encoded) || encoded.Length > 7 * 1024 * 1024) throw new ArgumentException("图片为空或超过 5 MB。 ");
        byte[] data;
        try { data = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new ArgumentException("图片编码无效。 "); }
        if (data.Length == 0 || data.Length > 5 * 1024 * 1024) throw new ArgumentException("图片为空或超过 5 MB。 ");
        bool png = data.Length >= 8 && data.AsSpan(0, 8).SequenceEqual(new byte[] { 137,80,78,71,13,10,26,10 });
        bool jpg = data.Length >= 3 && data[0] == 0xff && data[1] == 0xd8 && data[2] == 0xff;
        if (!png && !jpg) throw new ArgumentException("仅支持 PNG、JPG 图片。 ");
        var name = Guid.NewGuid().ToString("N") + (png ? ".png" : ".jpg");
        var directory = DirectoryPath(dataDirectory);
        Directory.CreateDirectory(directory);
        using var file = new FileStream(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(data); file.Flush(true);
        return name;
    }
    public static string? PathFor(string? name, string dataDirectory)
    {
        if (name is null || !SafeName.IsMatch(name)) return null;
        var target = Path.Combine(DirectoryPath(dataDirectory), name);
        if (!File.Exists(target))
        {
            var previous = Path.Combine(ToolStore.StorageDirectory(dataDirectory), "tool-images", name);
            var legacy = File.Exists(previous) ? previous : LegacyPathFor(name);
            if (legacy is not null && File.Exists(legacy))
            {
                Directory.CreateDirectory(DirectoryPath(dataDirectory));
                File.Copy(legacy, target, false);
            }
        }
        return target;
    }
}
