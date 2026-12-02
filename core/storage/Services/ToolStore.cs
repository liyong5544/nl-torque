using Nl.Torque.SignalProcessing;
using Microsoft.Data.Sqlite;
using Nl.Torque.Models;
using System.Text.Json;

namespace Nl.Torque.Services;

public sealed class DuplicateToolSerialException() : InvalidOperationException("工具序列号已存在，请输入其他序列号。") { }

/// <summary>Current catalog only; waveform history lives in bounded SQLite shards.</summary>
public sealed partial class ToolStore
{
    private readonly string _directory;
    private readonly Action _authorizeConfiguration;
    private readonly string _calibrationPath;
    private string _activeDirectory;
    private HistoryShardStore _history;
    private CalibrationDocument _calibration = new();
    private bool _initialized;
    private readonly object _initializeSync;
    public string DataDirectory => _activeDirectory;
    public event EventHandler? ToolsChanged;

    private void NotifyToolsChanged()
    {
        var handlers = ToolsChanged;
        if (handlers is null) return;
        foreach (EventHandler handler in handlers.GetInvocationList())
        {
            try { handler(this, EventArgs.Empty); }
            catch (Exception error) { System.Diagnostics.Trace.WriteLine("Tool catalog refresh: " + error); }
        }
    }

    // An explicit independent directory and authorization callback are mandatory.
    public ToolStore(string directory, Action authorizeConfiguration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _authorizeConfiguration = authorizeConfiguration ?? throw new ArgumentNullException(nameof(authorizeConfiguration));
        _directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        _initializeSync = StorageGates.GetOrAdd(_directory, _ => new object());
        _activeDirectory = StorageDirectory(_directory);
        _calibrationPath = Path.Combine(_activeDirectory, CalibrationFile);
        _history = new HistoryShardStore(Path.Combine(_activeDirectory, "history"));
    }

    public void Initialize()
    {
        lock (_initializeSync)
        {
            if (_initialized) return;
            Directory.CreateDirectory(_directory);
            // A whole-directory rename publishes a completely validated import. Failed
            // staging directories remain available for diagnosis; no partial store is used.
            var imageSeedOnly = Directory.Exists(_activeDirectory)
                && !Directory.EnumerateFiles(_activeDirectory).Any()
                && Directory.EnumerateDirectories(_activeDirectory).All(path => Path.GetFileName(path) == "images");
            if (!Directory.Exists(_activeDirectory) || imageSeedOnly)
            {
                var destination = _activeDirectory;
                var stage = Path.Combine(_directory, "migration-" + Guid.NewGuid().ToString("N"));
                _activeDirectory = stage;
                _history = new HistoryShardStore(Path.Combine(stage, "history"));
                try
                {
                    if (imageSeedOnly) PortableData.CopyDirectory(destination, stage);
                    CreateCatalog();
                    _history.Initialize();
                    var legacy = Path.Combine(_directory, "torque.db");
                    if (File.Exists(legacy)) CatalogMigration.Import(legacy, this, _history);
                    ValidateCatalog();
                    File.WriteAllText(Path.Combine(stage, "READY"), "schema=2\n");
                    string? seedBackup = null;
                    if (imageSeedOnly)
                    {
                        seedBackup = Path.Combine(_directory, "migration-image-seed-" + Guid.NewGuid().ToString("N"));
                        Directory.Move(destination, seedBackup);
                    }
                    try { Directory.Move(stage, destination); }
                    catch
                    {
                        if (seedBackup is not null && !Directory.Exists(destination)) Directory.Move(seedBackup, destination);
                        throw;
                    }
                    // The image seed is now in the published settings; this backup is generated staging only.
                    if (seedBackup is not null) Directory.Delete(seedBackup, true);
                }
                finally
                {
                    _activeDirectory = destination;
                    _history = new HistoryShardStore(Path.Combine(destination, "history"));
                }
            }
            if (!File.Exists(Path.Combine(_activeDirectory, LayoutReadyFile)))
            {
                if (!File.Exists(Path.Combine(_activeDirectory, "READY")))
                    throw new InvalidDataException("数据库迁移未完成，已停止启动以保护原数据。");
                MigrateFileLayout();
            }
            _separatedCatalog = true;
            CopyLegacyToolImages(ReadTypes(TypesPath));
            ValidateCatalog();
            using (var connection = Open())
            using (var command = connection.CreateCommand())
                ValidateToolTypeReferences(command, ReadTypes(TypesPath));
            _history.Initialize();
            _calibration = ReadCalibrationFile(_calibrationPath);
            _initialized = true;
        }
    }

    private sealed class CalibrationDocument
    {
        public CalibrationDocument() { }
        public int Schema { get; set; } = 1;
        public List<CalibrationSensor> Sensors { get; set; } = [];
    }

    private sealed class CalibrationSensor
    {
        public CalibrationSensor() { }
        public TorqueSensorProfile Profile { get; set; } = new();
        public List<StoredCalibrationPoint> Points { get; set; } = [];
    }

    private sealed class StoredCalibrationPoint
    {
        public StoredCalibrationPoint() { }
        public int Sequence { get; set; }
        public double StandardTorque { get; set; }
        public double RawValue { get; set; }
        public double CalculatedTorque { get; set; }
        public double Error { get; set; }
        public string Phase { get; set; } = "未记录";
        public DateTime? CapturedAt { get; set; }

        public static StoredCalibrationPoint From(CalibrationPoint point) => new()
        {
            Sequence = point.Sequence, StandardTorque = point.StandardTorque,
            RawValue = point.RawValue, CalculatedTorque = point.CalculatedTorque,
            Error = point.Error, Phase = point.Phase, CapturedAt = point.CapturedAt
        };

        public CalibrationPoint ToModel() => new()
        {
            Sequence = Sequence, StandardTorque = StandardTorque, RawValue = RawValue,
            CalculatedTorque = CalculatedTorque, Error = Error, Phase = Phase,
            CapturedAt = CapturedAt, HasReading = true
        };
    }

    private static readonly JsonSerializerOptions ConfigurationJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All),
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        IgnoreReadOnlyProperties = true
    };

    private CalibrationDocument ReadCalibrationFile(string path)
    {
        try
        {
            var json = File.ReadAllText(path);
            using (var parsed = JsonDocument.Parse(json)) ValidateCalibrationShape(parsed.RootElement);
            var document = JsonSerializer.Deserialize<CalibrationDocument>(json, ConfigurationJsonOptions)
                ?? throw new InvalidDataException("标定配置为空。");
            ValidateCalibration(document);
            return document;
        }
        catch (InvalidDataException) { throw; }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"标定配置无效，已停止启动且未回落 SQLite：{path}", error);
        }
    }

    private static void ValidateCalibrationShape(JsonElement root)
    {
        RequireProperties(root, "schema", "sensors");
        if (root.GetProperty("sensors").ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("标定配置 sensors 必须是数组。");
        foreach (var entry in root.GetProperty("sensors").EnumerateArray())
        {
            RequireProperties(entry, "profile", "points");
            var profile = entry.GetProperty("profile");
            RequireProperties(profile, "channel", "sensor_type", "name", "model", "serial_number",
                "manufacturer", "range_minimum", "range_maximum", "unit", "rated_output",
                "accuracy_percent", "excitation_voltage", "calibration_slope", "calibration_offset",
                "calibration_method", "calibration_zero_raw", "calibration_maximum", "zero_raw_offset",
                "zero_drift_date", "calibration_date", "calibration_valid_until", "filter_window_size");
            if (entry.GetProperty("points").ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("标定配置 points 必须是数组。");
            foreach (var point in entry.GetProperty("points").EnumerateArray())
                RequireProperties(point, "sequence", "standard_torque", "raw_value",
                    "calculated_torque", "error", "phase", "captured_at");
        }
    }

    private static void RequireProperties(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object || names.Any(name => !value.TryGetProperty(name, out _)))
            throw new InvalidDataException("标定配置缺少必需字段。");
    }

    private static void ValidateCalibration(CalibrationDocument document)
    {
        if (document.Schema != 1 || document.Sensors is null)
            throw new InvalidDataException("不支持此标定配置结构版本。");
        var channels = new HashSet<int>();
        foreach (var entry in document.Sensors)
        {
            var sensor = entry?.Profile ?? throw new InvalidDataException("标定配置包含空传感器。");
            if (sensor.Channel is < 0 or > 5 || !channels.Add(sensor.Channel))
                throw new InvalidDataException("标定配置的通道必须是唯一的 CH0～CH5。");
            if (new[] { sensor.SensorType, sensor.Name, sensor.Model, sensor.SerialNumber,
                    sensor.Manufacturer, sensor.Unit, sensor.CalibrationMethod }.Any(value => value is null) ||
                !Finite(sensor.RangeMinimum, sensor.RangeMaximum, sensor.RatedOutput,
                    sensor.ExcitationVoltage, sensor.CalibrationSlope, sensor.CalibrationOffset,
                    sensor.ZeroRawOffset) ||
                sensor.AccuracyPercent is { } accuracy && !double.IsFinite(accuracy) ||
                sensor.CalibrationZeroRaw is { } zero && !double.IsFinite(zero) ||
                sensor.CalibrationMaximum is { } maximum && !double.IsFinite(maximum))
                throw new InvalidDataException($"CH{sensor.Channel} 标定配置包含无效字段。");
            if (entry.Points is null)
                throw new InvalidDataException($"CH{sensor.Channel} 标定点缺失。");
            var sequences = new HashSet<int>();
            foreach (var point in entry.Points)
                if (point is null || point.Sequence < 1 || !sequences.Add(point.Sequence) || point.Phase is null ||
                    !Finite(point.StandardTorque, point.RawValue, point.CalculatedTorque, point.Error))
                    throw new InvalidDataException($"CH{sensor.Channel} 标定点无效。");
        }
    }

    private static bool Finite(params double[] values) => values.All(double.IsFinite);

    private void WriteCalibrationFile(CalibrationDocument document, string? destination = null)
    {
        var path = destination ?? _calibrationPath;
        document.Sensors = document.Sensors.OrderBy(item => item.Profile.Channel).ToList();
        foreach (var item in document.Sensors)
            item.Points = item.Points.OrderBy(point => point.Sequence).ToList();
        ValidateCalibration(document);
        var json = JsonSerializer.Serialize(document, ConfigurationJsonOptions) + Environment.NewLine;
        var directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException("标定配置路径无效。");
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, ".calibration-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, 4096, FileOptions.WriteThrough))
            using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false)))
            {
                writer.Write(json);
                writer.Flush();
                stream.Flush(true);
            }
            var verified = ReadCalibrationFile(temporary);
            if (JsonSerializer.Serialize(verified, ConfigurationJsonOptions) + Environment.NewLine != json)
                throw new InvalidDataException("标定配置写入后回读不一致。");
            if (File.Exists(path))
                File.Replace(temporary, path, path + ".bak", true);
            else
                File.Move(temporary, path);
            if (destination is null) _calibration = ReadCalibrationFile(path);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private void CreateCatalog()
    {
        Directory.CreateDirectory(_activeDirectory);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE tools (
                id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL,
                serial_number TEXT NOT NULL UNIQUE, type TEXT NOT NULL, sensor TEXT NOT NULL,
                test_mode TEXT NOT NULL, unit TEXT NOT NULL, threshold REAL NOT NULL,
                target REAL NOT NULL, tolerance REAL NOT NULL, upper_limit REAL NOT NULL,
                lower_limit REAL NOT NULL, calibration_days INTEGER NOT NULL,
                calibration_date TEXT NOT NULL, created_at TEXT NOT NULL,
                invert_torque INTEGER NOT NULL CHECK(invert_torque IN (0,1)),
                filter_window INTEGER NOT NULL DEFAULT 40 CHECK(filter_window IN (1,5,10,20,40,50)),
                measurement_duration_ms INTEGER NOT NULL DEFAULT 200 CHECK(measurement_duration_ms IN (100,200,500)),
                peak_sensitivity REAL NOT NULL DEFAULT 0.05 CHECK(peak_sensitivity IN (0.025,0.05,0.1))
            );
            CREATE TABLE torque_sensors (
                channel INTEGER PRIMARY KEY CHECK(channel BETWEEN 0 AND 5),
                sensor_type TEXT NOT NULL, name TEXT NOT NULL, model TEXT NOT NULL,
                serial_number TEXT NOT NULL, manufacturer TEXT NOT NULL,
                range_minimum REAL NOT NULL, range_maximum REAL NOT NULL,
                unit TEXT NOT NULL, rated_output REAL NOT NULL, accuracy REAL,
                excitation_voltage REAL NOT NULL, calibration_slope REAL NOT NULL,
                calibration_offset REAL NOT NULL, zero_raw_offset REAL NOT NULL,
                zero_drift_date TEXT, calibration_date TEXT, calibration_valid_until TEXT,
                filter_window INTEGER NOT NULL CHECK(filter_window IN (1,5,10,20,50)),
                calibration_method TEXT NOT NULL DEFAULT 'legacy',
                calibration_zero_raw REAL, calibration_maximum REAL
            );
            CREATE TABLE calibration_points (
                channel INTEGER NOT NULL REFERENCES torque_sensors(channel) ON DELETE CASCADE,
                sequence INTEGER NOT NULL, standard_torque REAL NOT NULL,
                raw_value REAL NOT NULL, calculated_torque REAL NOT NULL, error REAL NOT NULL,
                phase TEXT NOT NULL DEFAULT '未记录', captured_at TEXT,
                PRIMARY KEY(channel,sequence)
            );
            CREATE TABLE tool_types (
                name TEXT PRIMARY KEY COLLATE NOCASE,
                image_file TEXT NOT NULL DEFAULT '', created_at TEXT NOT NULL
            );
            INSERT INTO tool_types(name,image_file,created_at) VALUES
              ('卡塔扳手','','2000-01-01T00:00:00+08:00'),('离合器工具','','2000-01-01T00:00:00+08:00'),
              ('拧紧机','','2000-01-01T00:00:00+08:00'),('数显扳手','','2000-01-01T00:00:00+08:00'),
              ('冲击工具','','2000-01-01T00:00:00+08:00'),('气动离合器工具','','2000-01-01T00:00:00+08:00'),
              ('油压脉冲','','2000-01-01T00:00:00+08:00');
            PRAGMA user_version=2;
            """;
        command.ExecuteNonQuery();
    }

    private void EnsureCatalogColumns()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version";
        if (Convert.ToInt32(command.ExecuteScalar()) != 2)
            throw new InvalidDataException("不支持此数据库结构版本。");
        // Additive schema=2 upgrades leave every existing coefficient, zero and raw sample intact.
        foreach (var (table, column, definition) in new[]
        {
            ("tools", "filter_window", "INTEGER NOT NULL DEFAULT 40 CHECK(filter_window IN (1,5,10,20,40,50))"),
            ("tools", "inspection_enabled", "INTEGER NOT NULL DEFAULT 0 CHECK(inspection_enabled IN (0,1))"),
            ("tools", "production_line", "TEXT NOT NULL DEFAULT ''"),
            ("tools", "measurement_duration_ms", "INTEGER NOT NULL DEFAULT 200 CHECK(measurement_duration_ms IN (100,200,500))"),
            ("tools", "peak_sensitivity", "REAL NOT NULL DEFAULT 0.05 CHECK(peak_sensitivity IN (0.025,0.05,0.1))"),
            ("tools", "angle_target_deg", "REAL"),
            ("tools", "angle_tolerance_percent", "REAL"),
            ("torque_sensors", "calibration_method", "TEXT NOT NULL DEFAULT 'legacy'"),
            ("torque_sensors", "calibration_zero_raw", "REAL"),
            ("torque_sensors", "calibration_maximum", "REAL"),
            ("calibration_points", "phase", "TEXT NOT NULL DEFAULT '未记录'"),
            ("calibration_points", "captured_at", "TEXT")
        })
        {
            command.CommandText = $"PRAGMA table_info({table})";
            var exists = false;
            using (var reader = command.ExecuteReader())
                while (reader.Read()) exists |= reader.GetString(1) == column;
            if (exists) continue;
            command.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition}";
            command.ExecuteNonQuery();
        }
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS production_lines (name TEXT PRIMARY KEY COLLATE NOCASE);
            INSERT OR IGNORE INTO production_lines(name)
                SELECT trim(production_line) FROM tools WHERE trim(production_line) <> '';
            CREATE TRIGGER IF NOT EXISTS remember_production_line_on_insert AFTER INSERT ON tools
                WHEN trim(NEW.production_line) <> ''
                BEGIN INSERT INTO production_lines(name) VALUES(trim(NEW.production_line)) ON CONFLICT(name) DO NOTHING; END;
            CREATE TRIGGER IF NOT EXISTS remember_production_line_on_update AFTER UPDATE OF production_line ON tools
                WHEN trim(NEW.production_line) <> ''
                BEGIN INSERT INTO production_lines(name) VALUES(trim(NEW.production_line)) ON CONFLICT(name) DO NOTHING; END;
            """;
        command.ExecuteNonQuery();
        command.CommandText = "CREATE TABLE IF NOT EXISTS tool_types (name TEXT PRIMARY KEY COLLATE NOCASE, image_file TEXT NOT NULL DEFAULT '', created_at TEXT NOT NULL)";
        command.ExecuteNonQuery();
        command.CommandText = "CREATE TABLE IF NOT EXISTS tool_type_seed (id INTEGER PRIMARY KEY CHECK(id=1))";
        command.ExecuteNonQuery();
        command.CommandText = "SELECT count(*) FROM tool_type_seed WHERE id=1";
        var needsSeed = Convert.ToInt32(command.ExecuteScalar()) == 0;
        if (needsSeed) foreach (var name in new[] { "卡塔扳手", "离合器工具", "拧紧机", "数显扳手", "冲击工具", "气动离合器工具" })
        {
            command.CommandText = "INSERT OR IGNORE INTO tool_types(name,image_file,created_at) VALUES($name,'',$created)";
            command.Parameters.Clear(); Add(command, ("name", name), ("created", BeijingClock.ToIsoString(BeijingClock.Now.DateTime)));
            command.ExecuteNonQuery();
        }
        if (needsSeed) { command.Parameters.Clear(); command.CommandText = "INSERT INTO tool_type_seed(id) VALUES(1)"; command.ExecuteNonQuery(); }
        command.CommandText = "INSERT OR IGNORE INTO tool_types(name,image_file,created_at) SELECT DISTINCT type,'',created_at FROM tools WHERE trim(type)<>''";
        command.Parameters.Clear(); command.ExecuteNonQuery();
        // tool_types is case-insensitive, while legacy tools.type values were not.
        // Store the catalog spelling once so every filter and selector observes
        // the same type value after an additive schema check.
        command.CommandText = "UPDATE tools SET type=(SELECT tt.name FROM tool_types tt " +
            "WHERE tt.name=tools.type COLLATE NOCASE LIMIT 1) WHERE EXISTS " +
            "(SELECT 1 FROM tool_types tt WHERE tt.name=tools.type COLLATE NOCASE)";
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    internal SqliteConnection Open() => OpenCatalog(CatalogPath);

    private static SqliteConnection OpenCatalog(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false, ForeignKeys = true, DefaultTimeout = 10
        }.ToString());
        try
        {
            connection.Open();
            connection.CreateCollation("TOOL_SERIAL", (left, right) =>
                StringComparer.OrdinalIgnoreCase.Compare(left?.Trim(), right?.Trim()));
            using var command = connection.CreateCommand();
            // DELETE journals and DB are separately capped below 100 MB. Spill is off
            // so a transaction cannot repeatedly append the same pages to its journal.
            command.CommandText = "PRAGMA page_size=4096; PRAGMA journal_mode=DELETE; " +
                "PRAGMA synchronous=FULL; PRAGMA cache_spill=OFF; PRAGMA max_page_count=21972;";
            command.ExecuteNonQuery();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private void ValidateCatalog()
    {
        if (!File.Exists(CatalogPath))
            throw new InvalidDataException("配置数据库缺失。");
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        if (Convert.ToInt32(command.ExecuteScalar()) != (_separatedCatalog ? 3 : 2))
            throw new InvalidDataException("不支持此数据库结构版本。");
        command.CommandText = "PRAGMA quick_check";
        if (!string.Equals(Convert.ToString(command.ExecuteScalar()), "ok", StringComparison.Ordinal))
            throw new InvalidDataException("配置数据库完整性检查失败。");
    }

    public List<TorqueSensorProfile> LoadSensors()
    {
        Initialize();
        lock (_initializeSync)
        {
            _calibration = ReadCalibrationFile(_calibrationPath);
            return _calibration.Sensors.OrderBy(item => item.Profile.Channel)
                .Select(item => item.Profile.Copy()).ToList();
        }
    }

    private List<TorqueSensorProfile> LoadSensorsFromCatalog()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT channel,sensor_type,name,model,serial_number,manufacturer," +
            "range_minimum,range_maximum,unit,rated_output,accuracy,excitation_voltage," +
            "calibration_slope,calibration_offset,zero_raw_offset,zero_drift_date," +
            "calibration_date,calibration_valid_until,filter_window,calibration_method," +
            "calibration_zero_raw,calibration_maximum FROM torque_sensors ORDER BY channel";
        using var r = command.ExecuteReader();
        var sensors = new List<TorqueSensorProfile>();
        while (r.Read()) sensors.Add(new TorqueSensorProfile
        {
            Channel = r.GetInt32(0), SensorType = r.GetString(1), Name = r.GetString(2),
            Model = r.GetString(3), SerialNumber = r.GetString(4), Manufacturer = r.GetString(5),
            RangeMinimum = r.GetDouble(6), RangeMaximum = r.GetDouble(7), Unit = r.GetString(8),
            RatedOutput = r.GetDouble(9), AccuracyPercent = r.IsDBNull(10) ? null : r.GetDouble(10),
            ExcitationVoltage = r.GetDouble(11), CalibrationSlope = r.GetDouble(12),
            CalibrationOffset = r.GetDouble(13), ZeroRawOffset = r.GetDouble(14),
            ZeroDriftDate = r.IsDBNull(15) ? null : BeijingClock.Parse(r.GetString(15)).DateTime,
            CalibrationDate = r.IsDBNull(16) ? null : DateTime.Parse(r.GetString(16)),
            CalibrationValidUntil = r.IsDBNull(17) ? null : DateTime.Parse(r.GetString(17)),
            FilterWindowSize = r.GetInt32(18), CalibrationMethod = r.GetString(19),
            CalibrationZeroRaw = r.IsDBNull(20) ? null : r.GetDouble(20),
            CalibrationMaximum = r.IsDBNull(21) ? null : r.GetDouble(21)
        });
        return sensors;
    }

    public void SaveSensor(TorqueSensorProfile sensor, TorqueSensorProfile? expected = null)
    {
        _authorizeConfiguration();
        Initialize();
        lock (_initializeSync)
        {
            var document = ReadCalibrationFile(_calibrationPath);
            var entry = document.Sensors.SingleOrDefault(item => item.Profile.Channel == sensor.Channel);
            if (expected is not null && (entry is null || entry.Profile.CalibrationRevision() != expected.CalibrationRevision()))
                throw new InvalidOperationException("传感器配置已改变，请重新确认。" );
            if (entry is null)
                document.Sensors.Add(new CalibrationSensor { Profile = sensor.Copy() });
            else
                entry.Profile = sensor.Copy();
            WriteCalibrationFile(document);
        }
    }

    public void SaveVerifiedChannelConfiguration(TorqueSensorProfile sensor, TorqueSensorProfile journal)
    {
        _authorizeConfiguration();
        Initialize();
        lock (_initializeSync)
        {
            var document = ReadCalibrationFile(_calibrationPath);
            var entry = document.Sensors.SingleOrDefault(item => item.Profile.Channel == sensor.Channel);
            if (entry is null || entry.Profile.CalibrationRevision() != journal.CalibrationRevision())
                throw new InvalidOperationException("传感器配置已改变，请重新确认。");
            entry.Profile = sensor.Copy();
            if (sensor.RequiresHardwareCalibration) entry.Points = [];
            WriteCalibrationFile(document);
        }
    }

    private static void SaveSensorToCatalog(SqliteConnection connection, SqliteTransaction? transaction,
        TorqueSensorProfile sensor)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO torque_sensors
              (channel,sensor_type,name,model,serial_number,manufacturer,range_minimum,range_maximum,
               unit,rated_output,accuracy,excitation_voltage,calibration_slope,calibration_offset,
               zero_raw_offset,zero_drift_date,calibration_date,calibration_valid_until,filter_window,
               calibration_method,calibration_zero_raw,calibration_maximum)
            VALUES
              ($channel,$type,$name,$model,$serial,$manufacturer,$min,$max,$unit,$output,
               $accuracy,$excitation,$slope,$offset,$zero,$zeroDate,$date,$until,$filter,
               $method,$calibrationZero,$calibrationMaximum)
            ON CONFLICT(channel) DO UPDATE SET sensor_type=$type,name=$name,model=$model,
              serial_number=$serial,manufacturer=$manufacturer,range_minimum=$min,
              range_maximum=$max,unit=$unit,rated_output=$output,accuracy=$accuracy,
              excitation_voltage=$excitation,calibration_slope=$slope,calibration_offset=$offset,
              zero_raw_offset=$zero,zero_drift_date=$zeroDate,calibration_date=$date,
              calibration_valid_until=$until,filter_window=$filter,calibration_method=$method,
              calibration_zero_raw=$calibrationZero,calibration_maximum=$calibrationMaximum;
            """;
        Add(command, ("channel",sensor.Channel),("type",sensor.SensorType),("name",sensor.Name),
            ("model",sensor.Model),("serial",sensor.SerialNumber),("manufacturer",sensor.Manufacturer),
            ("min",sensor.RangeMinimum),("max",sensor.RangeMaximum),("unit",sensor.Unit),
            ("output",sensor.RatedOutput),("accuracy",sensor.AccuracyPercent),
            ("excitation",sensor.ExcitationVoltage),("slope",sensor.CalibrationSlope),
            ("offset",sensor.CalibrationOffset),("zero",sensor.ZeroRawOffset),
            ("zeroDate",sensor.ZeroDriftDate is { } d ? BeijingClock.ToIsoString(d) : null),
            ("date",sensor.CalibrationDate?.ToString("yyyy-MM-dd")),
            ("until",sensor.CalibrationValidUntil?.ToString("yyyy-MM-dd")),
            ("filter",MovingAverageFilter.NormalizeWindow(sensor.FilterWindowSize)),
            ("method",sensor.CalibrationMethod),("calibrationZero",sensor.CalibrationZeroRaw),
            ("calibrationMaximum",sensor.CalibrationMaximum));
        command.ExecuteNonQuery();
    }

    public void DeleteSensor(int channel)
    {
        _authorizeConfiguration();
        if (channel is < 0 or > 5) throw new ArgumentException("通道无效。", nameof(channel));
        Initialize();
        lock (_initializeSync)
        {
            var document = ReadCalibrationFile(_calibrationPath);
            if (!document.Sensors.Any(item => item.Profile.Channel == channel)) throw new InvalidOperationException("该通道未配置传感器。");
            var linked = LoadTools().Where(tool => !tool.IsPulseTool).Where(tool => {
                var match = System.Text.RegularExpressions.Regex.Match(tool.Sensor ?? "", @"^CH([0-5])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                return match.Success && int.Parse(match.Groups[1].Value) == channel;
            }).Select(tool => tool.Name).ToArray();
            if (linked.Length > 0) throw new InvalidOperationException($"该通道仍关联 {linked.Length} 个工具，请先修改工具的关联传感器。");
            document.Sensors.RemoveAll(item => item.Profile.Channel == channel);
            WriteCalibrationFile(document);
        }
    }

    public List<CalibrationPoint> LoadCalibrationPoints(int channel)
    {
        Initialize();
        lock (_initializeSync)
        {
            _calibration = ReadCalibrationFile(_calibrationPath);
            return _calibration.Sensors.SingleOrDefault(item => item.Profile.Channel == channel)?.Points
                .OrderBy(point => point.Sequence).Select(point => point.ToModel()).ToList() ?? [];
        }
    }

    private List<CalibrationPoint> LoadCalibrationPointsFromCatalog(int channel)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT sequence,standard_torque,raw_value,calculated_torque,error,phase,captured_at " +
            "FROM calibration_points WHERE channel=$channel ORDER BY sequence";
        Add(command,("channel",channel));
        using var r = command.ExecuteReader();
        var points = new List<CalibrationPoint>();
        while (r.Read()) points.Add(new CalibrationPoint
        {
            Sequence=r.GetInt32(0),StandardTorque=r.GetDouble(1),RawValue=r.GetDouble(2),
            CalculatedTorque=r.GetDouble(3),Error=r.GetDouble(4),HasReading=true,
            Phase=r.GetString(5),CapturedAt=r.IsDBNull(6) ? null : BeijingClock.Parse(r.GetString(6)).DateTime
        });
        return points;
    }

    public void SaveCalibration(TorqueSensorProfile sensor, IEnumerable<CalibrationPoint> points, TorqueSensorProfile? expected = null)
    {
        _authorizeConfiguration();
        Initialize();
        lock (_initializeSync)
        {
            var document = ReadCalibrationFile(_calibrationPath);
            var entry = document.Sensors.SingleOrDefault(item => item.Profile.Channel == sensor.Channel);
            if (expected is not null && (entry is null || entry.Profile.CalibrationRevision() != expected.CalibrationRevision()))
                throw new InvalidOperationException("传感器配置已改变，请重新确认并标定。");
            if (entry is null)
            {
                entry = new CalibrationSensor();
                document.Sensors.Add(entry);
            }
            entry.Profile = sensor.Copy();
            entry.Points = points.Select(StoredCalibrationPoint.From).ToList();
            WriteCalibrationFile(document);
        }
    }

    private static void SaveCalibrationPointsToCatalog(SqliteConnection connection, SqliteTransaction transaction,
        int channel, IEnumerable<CalibrationPoint> points)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM calibration_points WHERE channel=$channel";
        Add(command,("channel",channel));
        command.ExecuteNonQuery();
        foreach (var point in points)
        {
            command.Parameters.Clear();
            command.CommandText = "INSERT INTO calibration_points " +
                "(channel,sequence,standard_torque,raw_value,calculated_torque,error,phase,captured_at) " +
                "VALUES ($channel,$seq,$standard,$raw,$calculated,$error,$phase,$capturedAt)";
            Add(command,("channel",channel),("seq",point.Sequence),("standard",point.StandardTorque),
                ("raw",point.RawValue),("calculated",point.CalculatedTorque),("error",point.Error),
                ("phase",point.Phase),("capturedAt",point.CapturedAt is { } captured ? BeijingClock.ToIsoString(captured) : null));
            command.ExecuteNonQuery();
        }
    }

    internal void SaveLegacyCalibrationForSelfTest(TorqueSensorProfile sensor,
        IEnumerable<CalibrationPoint> points)
    {
        using var connection = OpenCatalog(Path.Combine(_activeDirectory, LegacyCatalogFile));
        using var transaction = connection.BeginTransaction();
        SaveSensorToCatalog(connection, transaction, sensor);
        SaveCalibrationPointsToCatalog(connection, transaction, sensor.Channel, points);
        transaction.Commit();
    }

    private const string ToolColumns = "id,name,serial_number,type_id,sensor,test_mode,unit,threshold,target," +
        "tolerance,upper_limit,lower_limit,calibration_days,calibration_date,created_at,invert_torque,filter_window," +
        "inspection_enabled,production_line,measurement_duration_ms,peak_sensitivity,angle_target_deg,angle_tolerance_percent";

    public List<ToolRecord> LoadTools(string? search = null)
    {
        Initialize();
        // Keep the database snapshot and the JSON read consistent with type edits.
        lock (_initializeSync)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT " + ToolColumns + " " +
                "FROM tools WHERE $search='' OR name LIKE $pattern OR serial_number LIKE $pattern OR " +
                "EXISTS(SELECT 1 FROM json_each($types) WHERE key=tools.type_id AND value LIKE $pattern) ORDER BY id";
            var result = new List<ToolRecord>();
            var types = ReadTypes(TypesPath).Types.ToDictionary(type => type.Id, type => type.Name);
            Add(command, ("search", search ?? ""), ("pattern", $"%{search}%"),
                ("types", string.IsNullOrEmpty(search) ? "{}" : JsonSerializer.Serialize(types)));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (!types.TryGetValue(reader.GetString(3), out var name))
                    throw new InvalidDataException("工具引用的类型在 JSON 中缺失。");
                result.Add(ReadTool(reader, name));
            }
            return result;
        }
    }

    public bool HasToolSerial(string serial, long exceptId = 0)
    {
        serial = serial.Trim();
        if (serial.Length is < 1 or > 128 || exceptId < 0)
            throw new ArgumentException("工具序列号或工具编号无效。");
        Initialize();
        using var connection = Open();
        return HasToolSerial(connection, null, serial, exceptId);
    }

    private static bool HasToolSerial(SqliteConnection connection, SqliteTransaction? transaction, string serial, long exceptId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM tools WHERE serial_number=$serial COLLATE TOOL_SERIAL AND id<>$id LIMIT 1";
        Add(command, ("serial", serial), ("id", exceptId));
        return command.ExecuteScalar() is not null;
    }

    public List<ToolTypeRecord> LoadToolTypes()
    {
        Initialize();
        lock (_initializeSync)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT type_id,count(*) FROM tools GROUP BY type_id";
            using var reader = command.ExecuteReader();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            while (reader.Read()) counts.Add(reader.GetString(0), reader.GetInt32(1));
            return ReadTypes(TypesPath).Types.OrderBy(type => TypeNameKey(type.Name), StringComparer.Ordinal)
                .Select(type => new ToolTypeRecord
                {
                    Name = type.Name, ImageFile = type.ImageFile, CreatedAt = type.CreatedAt,
                    ToolCount = counts.GetValueOrDefault(type.Id)
                }).ToList();
        }
    }

    public void SaveToolType(string? oldName, ToolTypeRecord type)
    {
        _authorizeConfiguration();
        Initialize();
        var name = type.Name.Trim();
        if (name.Length == 0) throw new InvalidOperationException("工具类型名称不能为空。");
        lock (_initializeSync)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction(deferred: false);
            var document = ReadTypes(TypesPath);
            var entry = oldName is null ? null : FindType(document, oldName);
            if (oldName is not null && entry is null)
                throw new InvalidOperationException("工具类型不存在，请刷新列表。");
            if (entry?.Name == ToolRecord.PulseToolType && name != entry.Name)
                throw new InvalidOperationException("油压脉冲类型不能重命名。");
            var duplicate = FindType(document, name);
            if (duplicate is not null && duplicate != entry)
                throw new InvalidOperationException("工具类型已存在。");
            entry ??= AddType(document, name, type.CreatedAt);
            entry.Name = name;
            entry.ImageFile = type.ImageFile;
            WriteTypes(TypesPath, document);
        }
        type.Name = name;
        NotifyToolsChanged();
    }

    public void DeleteToolType(string name)
    {
        _authorizeConfiguration();
        Initialize();
        lock (_initializeSync)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction(deferred: false);
            var document = ReadTypes(TypesPath);
            var entry = FindType(document, name)
                ?? throw new InvalidOperationException("工具类型不存在，请刷新列表。");
            if (entry.Name == ToolRecord.PulseToolType) throw new InvalidOperationException("油压脉冲类型不能删除。");
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT 1 FROM tools WHERE type_id=$id LIMIT 1";
            Add(command, ("id", entry.Id));
            if (command.ExecuteScalar() is not null)
                throw new InvalidOperationException("该类型已被工具使用，请先修改相关工具。");
            document.Types.Remove(entry);
            WriteTypes(TypesPath, document);
        }
        NotifyToolsChanged();
    }

    public void SaveTools(IEnumerable<ToolRecord> tools)
    {
        _authorizeConfiguration();
        Initialize();
        var pending = tools.ToList();
        var originals = pending.Select(tool => (Tool: tool, tool.Id, tool.Type)).ToList();
        lock (_initializeSync)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction(deferred: false);
            var document = ReadTypes(TypesPath);
            var count = document.Types.Count;
            try
            {
                foreach (var tool in pending) SaveTool(connection, transaction, document, tool);
                // Publish new types first so a failed or interrupted commit cannot leave dangling references.
                if (document.Types.Count != count) WriteTypes(TypesPath, document);
                transaction.Commit();
            }
            catch
            {
                foreach (var original in originals)
                {
                    original.Tool.Id = original.Id;
                    original.Tool.Type = original.Type;
                }
                throw;
            }
        }
        NotifyToolsChanged();
    }

    private static ToolRecord ReadTool(SqliteDataReader r, string typeName) => new()
        {
            Id=r.GetInt64(0),Name=r.GetString(1),SerialNumber=r.GetString(2),Type=typeName,
            Sensor=r.GetString(4),TestMode=r.GetString(5),Unit=r.GetString(6),Threshold=r.GetDouble(7),
            Target=r.GetDouble(8),Tolerance=r.GetDouble(9),UpperLimit=r.GetDouble(10),LowerLimit=r.GetDouble(11),
            CalibrationDays=r.GetInt32(12),CalibrationDate=DateTime.Parse(r.GetString(13)),
            CreatedAt=BeijingClock.Parse(r.GetString(14)).DateTime,InvertTorque=r.GetInt32(15)!=0,
            FilterWindowSize=r.GetInt32(16),InspectionEnabled=r.GetInt32(17)!=0,ProductionLine=r.GetString(18),MeasurementDurationMs=r.GetInt32(19),PeakSensitivity=r.GetDouble(20),
            AngleTargetDegrees = r.IsDBNull(21) ? null : r.GetDouble(21),
            AngleTolerancePercent = r.IsDBNull(22) ? null : r.GetDouble(22)
        };

    public ToolRecord SaveTool(ToolRecord tool)
    {
        SaveTools([tool]);
        return tool;
    }

    private static void SaveTool(SqliteConnection connection, SqliteTransaction transaction,
        ToolTypeDocument document, ToolRecord tool)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        if (tool.MeasurementDurationMs is not (100 or 200 or 500) || !Nl.Torque.SignalProcessing.FirstPeakTorqueAlgorithm.IsValidSensitivity(tool.PeakSensitivity)) throw new ArgumentException("持续时间或峰值灵敏度无效。");
        if (tool.AngleTargetDegrees.HasValue || tool.AngleTolerancePercent.HasValue)
        {
            if (tool.AngleTargetDegrees is not double angleTarget ||
                tool.AngleTolerancePercent is not double angleTolerance)
                throw new ArgumentException("请同时填写角度目标值和角度上下限比例，或同时留空。");
            if (!ToolRecord.IsValidAngleRange(angleTarget, angleTolerance))
                throw new ArgumentException("角度目标值须大于零，角度上下限比例须为 0 至小于 100%。");
        }
        if (HasToolSerial(connection, transaction, tool.SerialNumber.Trim(), tool.Id))
            throw new DuplicateToolSerialException();
        var requestedType = tool.Type.Trim();
        if (requestedType.Length == 0) throw new InvalidOperationException("工具类型不能为空。");
        var type = FindType(document, requestedType) ?? AddType(document, requestedType, BeijingClock.Now.DateTime);
        tool.Type = type.Name;
        command.CommandText = tool.Id == 0 ? """
            INSERT INTO tools (name,serial_number,type_id,sensor,test_mode,unit,threshold,target,tolerance,
              upper_limit,lower_limit,calibration_days,calibration_date,created_at,invert_torque,filter_window,
              inspection_enabled,production_line,measurement_duration_ms,peak_sensitivity,angle_target_deg,angle_tolerance_percent)
            VALUES ($name,$serial,$type,$sensor,$mode,$unit,$threshold,$target,$tolerance,
              $upper,$lower,$days,$date,$created,$invert,$filter,$inspection,$line,$duration,$sensitivity,$angleTarget,$angleTolerance);
            SELECT last_insert_rowid();
            """ : """
            UPDATE tools SET name=$name,serial_number=$serial,type_id=$type,sensor=$sensor,test_mode=$mode,
              unit=$unit,threshold=$threshold,target=$target,tolerance=$tolerance,upper_limit=$upper,
              lower_limit=$lower,calibration_days=$days,calibration_date=$date,created_at=$created,
              invert_torque=$invert,filter_window=$filter,inspection_enabled=$inspection,production_line=$line,
              measurement_duration_ms=$duration,peak_sensitivity=$sensitivity,angle_target_deg=$angleTarget,
              angle_tolerance_percent=$angleTolerance WHERE id=$id
            """;
        Add(command,("id",tool.Id),("name",tool.Name),("serial",tool.SerialNumber),
            ("type",type.Id),("sensor",tool.Sensor),("mode",tool.TestMode),("unit",tool.Unit),
            ("threshold",tool.Threshold),("target",tool.Target),("tolerance",tool.Tolerance),
            ("upper",tool.UpperLimit),("lower",tool.LowerLimit),("days",tool.CalibrationDays),
            ("date",tool.CalibrationDate.ToString("yyyy-MM-dd")),
            ("created",BeijingClock.ToIsoString(tool.CreatedAt)),("invert",tool.InvertTorque?1:0),
            ("filter",MovingAverageFilter.NormalizeWindow(tool.FilterWindowSize)),
            ("inspection",tool.InspectionEnabled?1:0),("line",tool.ProductionLine),("duration",tool.MeasurementDurationMs),("sensitivity",tool.PeakSensitivity),
            ("angleTarget",tool.AngleTargetDegrees),("angleTolerance",tool.AngleTolerancePercent));
        if (tool.Id == 0)
            tool.Id = Convert.ToInt64(command.ExecuteScalar());
        else if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("工具不存在或已被删除，请刷新工具列表后重试。");
    }

    public string[] LoadProductionLines()
    {
        Initialize();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM production_lines ORDER BY name COLLATE NOCASE";
        using var reader = command.ExecuteReader();
        var lines = new List<string>();
        while (reader.Read()) lines.Add(reader.GetString(0));
        return lines.ToArray();
    }

    /// <summary>Explicit normal-startup opt-in; never changes migration/bootstrap tool counts.</summary>
    public void DeleteTool(long id)
    {
        _authorizeConfiguration();
        Initialize();
        lock (_initializeSync)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction(deferred: false);
            var pulse = FindType(ReadTypes(TypesPath), ToolRecord.PulseToolType);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            Add(command, ("id", id), ("pulse", pulse?.Id ?? ""));
            command.CommandText = "DELETE FROM tools WHERE id=$id AND type_id<>$pulse";
            if (command.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("工具不存在或已被删除，请刷新工具列表后重试。");
            transaction.Commit();
        }
        NotifyToolsChanged();
    }

    public void AddTestRecord(TestRecord record,IReadOnlyList<double> samples) => _history.Add(record,samples);
    public long AddTestRecordOnce(TestRecord record, IReadOnlyList<double> samples, string receiptKey) => _history.AddOnce(record,samples,receiptKey);
    public List<TestRecord> LoadHistory(long? toolId=null,string? search=null) => _history.LoadHistory(toolId,search);
    public List<TestRecord> QueryHistory(long? toolId=null,string? search=null,int offset=0,int limit=100,
        string? result=null,DateTimeOffset? startedFrom=null,DateTimeOffset? startedBefore=null,IReadOnlyList<long>? toolIds=null,IReadOnlyList<long>? recordIds=null,string? category=null) =>
        _history.Query(toolId,search,offset,limit,result,startedFrom,startedBefore,toolIds,recordIds,category);
    public long CountHistory(long? toolId=null,string? search=null,string? result=null,
        DateTimeOffset? startedFrom=null,DateTimeOffset? startedBefore=null,IReadOnlyList<long>? toolIds=null,string? category=null) =>
        _history.Count(toolId,search,result,startedFrom,startedBefore,toolIds,category);
    public double[]? LoadTestSamples(long id) => _history.LoadSamples(id);
    public bool IsHistoryRecordVisible(long id) => _history.Contains(id);
    public int DeleteTestRecords(IEnumerable<long> ids) => _history.Delete(ids);
    public void CompactHistory() => _history.Compact();
    public List<DateTime> ListHistoryDates() => _history.ListRecordDates();

    internal static bool CalibrationMetadataSelfTest()
    {
        var directory = Directory.CreateTempSubdirectory("nl-calibration-metadata-").FullName;
        try
        {
            var store = new ToolStore(directory, () => { });
            store.Initialize();
            var calibrationPath = Path.Combine(store.DataDirectory, CalibrationFile);
            var migrationMarker = Path.Combine(store.DataDirectory, LayoutReadyFile);
            // Simulate an existing SQLite-only installation.
            foreach (var name in new[] { CalibrationFile, TypesFile, ToolsFile, LayoutReadyFile })
                File.Delete(Path.Combine(store.DataDirectory, name));
            var capturedAt = new DateTime(2026, 9, 6, 10, 20, 30);
            var sensor = new TorqueSensorProfile
            {
                Channel = 0, Name = "migration", SerialNumber = "migration-0",
                RatedOutput = 1.607, RangeMinimum = -100, RangeMaximum = 100,
                CalibrationSlope = 2.5, CalibrationOffset = -1.25, ZeroRawOffset = 4,
                CalibrationMethod = "least-squares", CalibrationZeroRaw = 4,
                CalibrationMaximum = 100, ZeroDriftDate = capturedAt,
                CalibrationDate = capturedAt.Date, CalibrationValidUntil = capturedAt.Date.AddDays(180)
            };
            var point = new CalibrationPoint
            {
                Sequence = 1, StandardTorque = 13.75, RawValue = 10,
                CalculatedTorque = 13.5, Error = -.25, Phase = "卸载", CapturedAt = capturedAt
            };
            if (point.HasReading) return false;
            store.SaveLegacyCalibrationForSelfTest(sensor, [point]);

            // A missing file migrates once from SQLite and leaves those rows untouched.
            store = new ToolStore(directory, () => { });
            store.Initialize();
            sensor = store.LoadSensors().Single();
            point = store.LoadCalibrationPoints(0).Single();
            if (!File.Exists(calibrationPath) || !File.Exists(migrationMarker) ||
                sensor.CalibrationMethod != "least-squares" ||
                sensor.CalibrationZeroRaw != 4 || sensor.CalibrationMaximum != 100 || sensor.CalibrationSlope != 2.5 ||
                sensor.CalibrationOffset != -1.25 || sensor.ZeroRawOffset != 4 || sensor.Convert(10) != 13.75 ||
                !point.HasReading || point.RawValue != 10 || point.StandardTorque != 13.75 ||
                point.CalculatedTorque != 13.5 || point.Error != -.25 ||
                point.Phase != "卸载" || point.CapturedAt != capturedAt) return false;

            // Normal writes replace JSON atomically; SaveSensor keeps the points.
            sensor.CalibrationSlope = 3;
            sensor.CalibrationOffset = 0;
            point.StandardTorque = point.CalculatedTorque = 18;
            point.Error = 0;
            store.SaveCalibration(sensor, [point]);
            sensor.ZeroRawOffset = 6;
            store.SaveSensor(sensor);
            if (!File.Exists(calibrationPath + ".bak")) return false;

            // Once present, JSON is authoritative even if the retained SQLite evidence differs.
            var stale = sensor.Copy();
            stale.CalibrationSlope = 99;
            stale.ZeroRawOffset = -99;
            store.SaveLegacyCalibrationForSelfTest(stale, []);
            store = new ToolStore(directory, () => { });
            store.Initialize();
            sensor = store.LoadSensors().Single();
            point = store.LoadCalibrationPoints(0).Single();
            if (sensor.CalibrationSlope != 3 || sensor.ZeroRawOffset != 6 || sensor.Convert(10) != 12 ||
                point.StandardTorque != 18 || point.CalculatedTorque != 18) return false;

            // A present but damaged JSON file must never fall back to the stale SQLite values.
            var validJson = File.ReadAllText(calibrationPath);
            File.WriteAllText(calibrationPath, "{");
            try { new ToolStore(directory, () => { }).Initialize(); return false; }
            catch (InvalidDataException) { }

            // Once marked, deletion also fails closed instead of resurrecting frozen SQLite values.
            File.WriteAllText(calibrationPath, validJson);
            File.Delete(calibrationPath);
            try { new ToolStore(directory, () => { }).Initialize(); return false; }
            catch (InvalidDataException) { return true; }
        }
        finally { Directory.Delete(directory, true); }
    }

    private static void Add(SqliteCommand command,params (string Name,object? Value)[] values)
    {
        foreach(var (name,value) in values) command.Parameters.AddWithValue("$"+name,value??DBNull.Value);
    }
}
