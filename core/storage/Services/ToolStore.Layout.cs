using Microsoft.Data.Sqlite;
using Nl.Torque.Models;
using System.Collections.Concurrent;
using System.Text.Json;

namespace Nl.Torque.Services;

public sealed partial class ToolStore
{
    private const string StorageDirectoryName = "settings";
    private const string LegacyCatalogFile = "catalog.db";
    private const string ToolsFile = "tools.db";
    private const string TypesFile = "tool-types.json";
    private const string CalibrationFile = "calibration.json";
    private const string LayoutReadyFile = "FILE-LAYOUT-READY";
    private const string LayoutPendingFile = "FILE-LAYOUT-PENDING";
    private static readonly ConcurrentDictionary<string, object> StorageGates = new();
    private bool _separatedCatalog;
    private string? _catalogOverridePath;

    public static string StorageDirectory(string dataDirectory) => PortableData.SettingsDirectory(dataDirectory);
    private string CatalogPath => _catalogOverridePath ?? Path.Combine(_activeDirectory, _separatedCatalog ? ToolsFile : LegacyCatalogFile);
    private string TypesPath => Path.Combine(_activeDirectory, TypesFile);

    public async Task<string> SaveCurvePngAsync(Stream source, long length)
    {
        if (length is < 8 or > 16 * 1024 * 1024)
            throw new ArgumentException("请选择不超过 16 MB 的 PNG 图片。");
        var png = new byte[(int)length];
        await source.ReadExactlyAsync(png);
        if (!png.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            throw new ArgumentException("PNG 图片格式无效。");

        Initialize();
        var directory = Path.Combine(_activeDirectory, "curve-png");
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            WriteAtomic(temporary, png);
            return ReportFileWriter.Publish(temporary, directory, "测试曲线", "png");
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private sealed class StoredToolType
    {
        public StoredToolType() { }
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string ImageFile { get; set; } = "";
        public DateTime CreatedAt { get; set; }
    }

    private sealed class ToolTypeDocument
    {
        public ToolTypeDocument() { }
        public required int Schema { get; set; }
        public required List<StoredToolType> Types { get; set; }
    }

    private static string TypeNameKey(string name) => string.Concat(name.Select(c => c is >= 'A' and <= 'Z' ? (char)(c + 32) : c));

    private static StoredToolType? FindType(ToolTypeDocument document, string name)
    {
        var key = TypeNameKey(name);
        return document.Types.Find(type => TypeNameKey(type.Name) == key);
    }

    private static StoredToolType AddType(ToolTypeDocument document, string name, DateTime createdAt)
    {
        var entry = new StoredToolType { Id = Guid.NewGuid().ToString("N"), Name = name, CreatedAt = createdAt };
        document.Types.Add(entry);
        return entry;
    }

    private static ToolTypeDocument ReadTypes(string path)
    {
        try
        {
            var document = JsonSerializer.Deserialize<ToolTypeDocument>(File.ReadAllText(path), ConfigurationJsonOptions);
            if (document is not { Schema: 1, Types: not null })
                throw new InvalidDataException("工具类型 JSON 版本无效。");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in document.Types)
            {
                if (entry is null || !Guid.TryParseExact(entry.Id, "N", out _) || !ids.Add(entry.Id) ||
                    string.IsNullOrWhiteSpace(entry.Name) || !names.Add(TypeNameKey(entry.Name)) || entry.ImageFile is null)
                    throw new InvalidDataException("工具类型 JSON 包含空值或重复的类型。");
            }
            return document;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"无法读取工具类型 JSON：{path}", error);
        }
    }

    private static void WriteTypes(string path, ToolTypeDocument document)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document, ConfigurationJsonOptions);
        WriteAtomic(path, bytes, temporary => ReadTypes(temporary));
    }

    private static void WriteAtomic(string path, byte[] bytes, Action<string>? validate = null)
    {
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            validate?.Invoke(temporary);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private ToolTypeDocument ReadLegacyTypes()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name,image_file,created_at FROM tool_types ORDER BY name";
        using var reader = command.ExecuteReader();
        var document = new ToolTypeDocument { Schema = 1, Types = [] };
        while (reader.Read())
            document.Types.Add(new StoredToolType
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = reader.GetString(0),
                ImageFile = reader.GetString(1),
                CreatedAt = BeijingClock.Parse(reader.GetString(2)).DateTime
            });
        return document;
    }

    private static void ValidateToolTypeReferences(SqliteCommand command, ToolTypeDocument types)
    {
        command.CommandText = "SELECT 1 FROM tools WHERE type_id NOT IN (SELECT value FROM json_each($ids)) LIMIT 1";
        Add(command, ("ids", JsonSerializer.Serialize(types.Types.Select(type => type.Id))));
        if (command.ExecuteScalar() is not null)
            throw new InvalidDataException("工具引用的类型在 JSON 中缺失。");
        command.Parameters.Clear();
    }

    private void MigrateFileLayout()
    {
        var ready = Path.Combine(_activeDirectory, LayoutReadyFile);
        var pending = Path.Combine(_activeDirectory, LayoutPendingFile);
        var names = new[] { ToolsFile, TypesFile, CalibrationFile };
        if (!File.Exists(pending) && names.Any(name => File.Exists(Path.Combine(_activeDirectory, name))))
            throw new InvalidDataException("数据目录的迁移标记缺失，请恢复原目录后再启动。");

        var stage = Path.Combine(_activeDirectory, ".layout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            var tools = Path.Combine(stage, ToolsFile);
            using (var from = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(_activeDirectory, LegacyCatalogFile),
                Mode = SqliteOpenMode.ReadOnly, Pooling = false
            }.ToString()))
            using (var copy = OpenCatalog(tools))
            {
                from.Open();
                from.BackupDatabase(copy);
            }

            _catalogOverridePath = tools;
            EnsureCatalogColumns();
            ValidateCatalog();
            var types = ReadLegacyTypes();
            var calibration = ReadLegacyCalibration();

            using (var connection = Open())
            using (var transaction = connection.BeginTransaction(deferred: false))
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    CREATE TEMP TABLE legacy_type_map (name TEXT PRIMARY KEY COLLATE NOCASE, id TEXT NOT NULL);
                    ALTER TABLE tools RENAME COLUMN type TO type_id;
                    """;
                command.ExecuteNonQuery();
                command.CommandText = "INSERT INTO legacy_type_map(name,id) VALUES($name,$id)";
                var id = command.Parameters.Add("$id", SqliteType.Text);
                var name = command.Parameters.Add("$name", SqliteType.Text);
                foreach (var type in types.Types)
                {
                    id.Value = type.Id;
                    name.Value = type.Name;
                    command.ExecuteNonQuery();
                }
                command.Parameters.Clear();
                command.CommandText = """
                    UPDATE tools SET type_id=COALESCE((SELECT id FROM legacy_type_map WHERE name=tools.type_id), '');
                    CREATE INDEX tools_by_type ON tools(type_id);
                    DROP TABLE tool_types;
                    DROP TABLE tool_type_seed;
                    DROP TABLE calibration_points;
                    DROP TABLE torque_sensors;
                    PRAGMA user_version=3;
                    """;
                command.ExecuteNonQuery();
                ValidateToolTypeReferences(command, types);
                transaction.Commit();
            }

            WriteTypes(Path.Combine(stage, TypesFile), types);
            WriteCalibrationFile(calibration, Path.Combine(stage, CalibrationFile));
            CopyLegacyToolImages(types);
            WriteAtomic(pending, "schema=3\n"u8.ToArray());
            foreach (var name in names)
                File.Move(Path.Combine(stage, name), Path.Combine(_activeDirectory, name), overwrite: true);
            WriteAtomic(ready, "schema=3\n"u8.ToArray());
            File.Delete(pending);
        }
        finally
        {
            _catalogOverridePath = null;
            Directory.Delete(stage, recursive: true);
        }
    }

    private CalibrationDocument ReadLegacyCalibration()
    {
        var legacy = Path.Combine(_directory, "config", "calibration.yaml");
        if (File.Exists(legacy)) return ReadCalibrationFile(legacy);
        if (File.Exists(Path.Combine(_activeDirectory, "CALIBRATION-YAML-MIGRATED")))
            throw new InvalidDataException($"旧标定配置缺失，已停止迁移：{legacy}");
        return new CalibrationDocument
        {
            Sensors = LoadSensorsFromCatalog().Select(sensor => new CalibrationSensor
            {
                Profile = sensor,
                Points = LoadCalibrationPointsFromCatalog(sensor.Channel).Select(StoredCalibrationPoint.From).ToList()
            }).ToList()
        };
    }

    private void CopyLegacyToolImages(ToolTypeDocument types)
    {
        foreach (var name in types.Types.Select(type => type.ImageFile).Distinct())
        {
            var destination = ToolImages.PathFor(name, _directory);
            if (destination is null || File.Exists(destination)) continue;
            var source = ToolImages.LegacyPathFor(name);
            if (source is null || !File.Exists(source)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            WriteAtomic(destination, File.ReadAllBytes(source));
        }
    }
}
