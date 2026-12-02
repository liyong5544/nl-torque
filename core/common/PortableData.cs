using System.Security.Cryptography;

namespace Nl.Torque.Services;

// Copy first, retain original files, and stop on conflicting data rather than overwrite it.
public static class PortableData
{
    public static void CopyDirectory(string source, string destination)
    {
        source = Path.GetFullPath(source); destination = Path.GetFullPath(destination);
        if (!Directory.Exists(source) || source == destination) return;
        if (destination.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("迁移目标不能位于来源目录内。");
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"迁移不支持链接文件：{file}");
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            if (File.Exists(target))
            {
                using var a = File.OpenRead(file); using var b = File.OpenRead(target);
                if (!SHA256.HashData(a).AsSpan().SequenceEqual(SHA256.HashData(b)))
                    throw new IOException($"迁移文件冲突，原文件均已保留：{file} → {target}");
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var temporary = target + ".migrating";
            File.Copy(file, temporary, true);
            File.Move(temporary, target);
        }
    }

    private static readonly object SettingsGate = new();
    public static string SettingsDirectory(string data)
    {
        data = Path.GetFullPath(data);
        var settings = Path.Combine(data, "settings");
        lock (SettingsGate)
        {
            var marker = Path.Combine(data, "SETTINGS-LAYOUT-READY");
            if (!File.Exists(marker))
            {
                CopyDirectory(Path.Combine(data, "store-v2"), settings);
                Directory.CreateDirectory(data);
                File.WriteAllText(marker, "1");
            }
        }
        return settings;
    }

    public static string Initialize()
    {
        var configured = Environment.GetEnvironmentVariable("NL_V3_DATA_DIR");
        var root = Environment.GetEnvironmentVariable("NL_V3_ROOT");
        if (string.IsNullOrWhiteSpace(root)) root = AppContext.BaseDirectory;
        root = Path.GetFullPath(root);
        var data = Path.GetFullPath(string.IsNullOrWhiteSpace(configured) ? Path.Combine(root, "data") : configured);
        if (Path.GetFileName(data) == "data-from-v3") data = Path.Combine(Path.GetDirectoryName(data)!, "data");
        var installMarker = Path.Combine(data, "INSTALL-DATA-READY");
        if (!File.Exists(installMarker))
        {
            var legacyRoot = Environment.GetEnvironmentVariable("NL_V4_LEGACY_ROOT");
            if (string.IsNullOrWhiteSpace(legacyRoot) && OperatingSystem.IsWindows())
                legacyRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NL", "TorqueV4");
            if (!string.IsNullOrWhiteSpace(legacyRoot) && Path.GetFullPath(legacyRoot) != root)
            {
                var previousData = Path.Combine(legacyRoot, "data");
                if (!Directory.Exists(Path.Combine(previousData, "settings")) && !Directory.Exists(Path.Combine(previousData, "store-v2")))
                    CopyDirectory(Path.Combine(legacyRoot, "data-from-v3"), data);
                CopyDirectory(previousData, data);
                CopyDirectory(Path.Combine(legacyRoot, "accounts"), Path.Combine(data, "accounts"));
                CopyDirectory(Path.Combine(legacyRoot, "uploads"), Path.Combine(data, "uploads"));
            }
            Directory.CreateDirectory(data);
            File.WriteAllText(installMarker, "1");
        }
        var marker = Path.Combine(data, "PORTABLE-DATA-READY");
        if (!File.Exists(marker))
        {
            CopyDirectory(Path.Combine(root, "data-from-v3"), data);
            var oldAccounts = Environment.GetEnvironmentVariable("NL_V4_LEGACY_USERS_DIR") ?? Environment.GetEnvironmentVariable("NL_V3_USERS_DIR");
            CopyDirectory(string.IsNullOrWhiteSpace(oldAccounts) ? Path.Combine(root, "accounts") : oldAccounts, Path.Combine(data, "accounts"));
            CopyDirectory(Path.Combine(data, "store-v2", "tool-images"), Path.Combine(data, "uploads"));
            var oldUploads = Environment.GetEnvironmentVariable("NL_V4_LEGACY_UPLOADS_DIR") ?? Environment.GetEnvironmentVariable("NL_V3_UPLOADS_DIR");
            CopyDirectory(string.IsNullOrWhiteSpace(oldUploads) ? Path.Combine(root, "uploads") : oldUploads, Path.Combine(data, "uploads"));
            Directory.CreateDirectory(data);
            File.WriteAllText(marker, "1");
        }
        SettingsDirectory(data);
        var imagesMarker = Path.Combine(data, "SETTINGS-IMAGES-READY");
        if (!File.Exists(imagesMarker))
        {
            var images = Path.Combine(data, "settings", "images");
            CopyDirectory(Path.Combine(data, "settings", "tool-images"), images);
            CopyDirectory(Path.Combine(data, "uploads"), images);
            Directory.CreateDirectory(images);
            File.WriteAllText(imagesMarker, "1");
        }
        ToolImages.EnsureDefaults(data);
        foreach (var name in new[] { "accounts", "curve", "扭矩工具", "点检" })
            Directory.CreateDirectory(Path.Combine(data, name));
        Environment.SetEnvironmentVariable("NL_V3_DATA_DIR", data);
        Environment.SetEnvironmentVariable("NL_V3_USERS_DIR", Path.Combine(data, "accounts"));
        // Keep the legacy uploads variable for legacy image discovery.
        return data;
    }
}
