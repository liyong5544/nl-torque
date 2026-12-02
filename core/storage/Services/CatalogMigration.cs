using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Nl.Torque.Models;

namespace Nl.Torque.Services;

/// <summary>One-time import of the last deployed torque.db schema. Never modifies its source.</summary>
internal static class CatalogMigration
{
    private const string ToolColumns =
        "id,name,serial_number,type,sensor,test_mode,unit,threshold,target,tolerance," +
        "upper_limit,lower_limit,calibration_days,calibration_date,created_at,invert_torque";
    private const string SensorColumns =
        "channel,sensor_type,name,model,serial_number,manufacturer,range_minimum,range_maximum," +
        "unit,rated_output,accuracy,excitation_voltage,calibration_slope,calibration_offset," +
        "zero_raw_offset,zero_drift_date,calibration_date,calibration_valid_until,filter_window";
    private const string PointColumns =
        "channel,sequence,standard_torque,raw_value,calculated_torque,error";

    internal static void Import(string legacyPath, ToolStore target, HistoryShardStore history)
    {
        using var source = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(legacyPath), Mode = SqliteOpenMode.ReadOnly,
            Pooling = false, DefaultTimeout = 30
        }.ToString());
        source.Open();
        // A deferred read transaction establishes a single consistent snapshot,
        // including any committed WAL pages, without taking a writer lock.
        using var snapshot = source.BeginTransaction(deferred: true);
        using (var check = SourceCommand(source, snapshot, "PRAGMA quick_check"))
        {
            if (!string.Equals(Convert.ToString(check.ExecuteScalar()), "ok", StringComparison.Ordinal))
                throw new InvalidDataException("旧 torque.db 完整性检查失败，已停止迁移。");
        }
        var expectedTools = SourceCount(source, snapshot, "tools");
        var expectedSensors = SourceCount(source, snapshot, "torque_sensors");
        var expectedPoints = SourceCount(source, snapshot, "calibration_points");
        var expectedRecords = SourceCount(source, snapshot, "test_records");
        using var historySequenceCommand = SourceCommand(source, snapshot,
            "SELECT COALESCE(MAX(seq),0) FROM sqlite_sequence WHERE name='test_records'");
        var historyIdHighWatermark = Convert.ToInt64(historySequenceCommand.ExecuteScalar(),
            CultureInfo.InvariantCulture);
        using var totalCommand = SourceCommand(source, snapshot,
            "SELECT COALESCE(SUM(sample_count),0) FROM test_records");
        var expectedSamples = Convert.ToInt64(totalCommand.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (history.Count() != 0) throw new InvalidOperationException("迁移目标历史库必须为空。");

        var directions = new Dictionary<int, int>();
        long tools, sensors, points;
        using (var destination = target.Open())
        using (var transaction = destination.BeginTransaction())
        {
            foreach (var table in new[] { "tools", "torque_sensors", "calibration_points" })
            {
                using var empty = destination.CreateCommand();
                empty.Transaction = transaction;
                empty.CommandText = $"SELECT COUNT(*) FROM {table}";
                if (Convert.ToInt64(empty.ExecuteScalar()) != 0)
                    throw new InvalidOperationException("迁移目标配置库必须为空。");
            }
            tools = CopyRows(source, snapshot, destination, transaction,
                "tools", ToolColumns, ToolColumns, null);
            sensors = CopyRows(source, snapshot, destination, transaction,
                "torque_sensors", SensorColumns, SensorColumns + ",direction", values =>
                {
                    var multiplier = LegacyDirectionMultiplier(Convert.ToString(values[19],
                        CultureInfo.InvariantCulture) ?? "");
                    directions.Add(Convert.ToInt32(values[0], CultureInfo.InvariantCulture), multiplier);
                    values[12] = Convert.ToDouble(values[12], CultureInfo.InvariantCulture) * multiplier;
                    values[13] = Convert.ToDouble(values[13], CultureInfo.InvariantCulture) * multiplier;
                });
            points = CopyRows(source, snapshot, destination, transaction,
                "calibration_points", PointColumns, PointColumns, values =>
                {
                    var channel = Convert.ToInt32(values[0], CultureInfo.InvariantCulture);
                    if (!directions.TryGetValue(channel, out var multiplier))
                        throw new InvalidDataException($"标定点引用了不存在的传感器通道 {channel}。");
                    values[2] = Convert.ToDouble(values[2], CultureInfo.InvariantCulture) * multiplier;
                    // The deployed calibration already multiplied calculated_torque
                    // by DirectionMultiplier and stored error = calculated - m * standard.
                    // Keep both signed values unchanged; only standard needs normalizing.
                });
            PreserveToolIdSequence(source, snapshot, destination, transaction);
            if (tools != expectedTools || sensors != expectedSensors || points != expectedPoints)
                throw new InvalidDataException("配置迁移行数校验失败。");
            transaction.Commit();
        }

        long records = 0, samplesVerified = 0;
        using (var command = SourceCommand(source, snapshot, """
            SELECT id,tool_id,tool_name,serial_number,started_at,ended_at,test_mode,channel,
                   sample_period_us,sample_rate_hz,dropped_samples,result_value,sample_count,
                   cm,cmk,result,sample_encoding,samples_blob
            FROM test_records ORDER BY id
            """))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var record = new TestRecord
                {
                    Id = reader.GetInt64(0), ToolId = reader.GetInt64(1),
                    ToolName = reader.GetString(2), SerialNumber = reader.GetString(3),
                    StartedAt = BeijingClock.Parse(reader.GetString(4)),
                    EndedAt = BeijingClock.Parse(reader.GetString(5)),
                    TestMode = reader.GetString(6), Channel = reader.GetInt32(7),
                    SamplePeriodMicroseconds = reader.GetInt64(8), SampleRateHz = reader.GetDouble(9),
                    DroppedSamples = reader.GetInt64(10), ResultValue = reader.GetDouble(11),
                    SampleCount = reader.GetInt32(12), Cm = reader.IsDBNull(13) ? null : reader.GetDouble(13),
                    Cmk = reader.IsDBNull(14) ? null : reader.GetDouble(14), Result = reader.GetString(15)
                };
                var legacyId = record.Id;
                var samples = ReadSamples(reader, record.Id, record.SampleCount);
                if (history.Import(record, samples) != legacyId || record.Id != legacyId)
                    throw new InvalidDataException($"历史记录 {legacyId} 的标识迁移失败。");
                var restored = history.LoadSamples(legacyId);
                if (restored is null || !SameBits(samples, restored))
                    throw new InvalidDataException($"历史记录 {record.Id} 的波形逐位校验失败。");
                records++;
                samplesVerified = checked(samplesVerified + restored.Length);
            }
        }
        history.ReserveIdHighWatermark(historyIdHighWatermark);
        if (records != expectedRecords || history.Count() != expectedRecords ||
            samplesVerified != expectedSamples)
            throw new InvalidDataException("历史记录或原始采样总数迁移校验失败。");
        snapshot.Commit();
        var report = new
        {
            schema = 2, importedAt = BeijingClock.ToIsoString(BeijingClock.Now),
            source = Path.GetFullPath(legacyPath), sourceOpenedReadOnly = true,
            consistentReadTransaction = true, tools, sensors, calibrationPoints = points,
            historyRecords = records, totalSamples = samplesVerified, historyIdHighWatermark,
            allWaveformsBitVerified = true, allCountsVerified = true,
            transformedNegativeChannels = directions.Where(pair => pair.Value == -1)
                .Select(pair => pair.Key).Order().ToArray(),
            retiredColumns = new[] { "tools.tool_number", "tools.angle", "tools.torque_direction",
                "torque_sensors.direction", "calibration_points.direction", "test_records.angle" }
        };
        File.WriteAllText(Path.Combine(target.DataDirectory, "migration-report.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    }

    // Exactly the deployed TorqueSensorProfile.DirectionMultiplier rule. The
    // legacy label "负向" alone did NOT invert; do not introduce new semantics.
    private static int LegacyDirectionMultiplier(string direction) =>
        direction.StartsWith("反向", StringComparison.Ordinal) || direction.Contains('-') ||
        direction.Contains('−') ? -1 : 1;

    private static long CopyRows(SqliteConnection source, SqliteTransaction snapshot,
        SqliteConnection destination, SqliteTransaction transaction, string table,
        string columns, string selection, Action<object[]>? transform)
    {
        using var read = SourceCommand(source, snapshot, $"SELECT {selection} FROM {table}");
        using var reader = read.ExecuteReader();
        using var insert = destination.CreateCommand();
        insert.Transaction = transaction;
        var count = columns.Split(',').Length;
        insert.CommandText = $"INSERT INTO {table} ({columns}) VALUES (" +
            string.Join(",", Enumerable.Range(0, count).Select(index => "$p" + index)) + ")";
        for (var index = 0; index < count; index++) insert.Parameters.AddWithValue("$p" + index, DBNull.Value);
        long copied = 0;
        while (reader.Read())
        {
            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            transform?.Invoke(values);
            for (var index = 0; index < count; index++) insert.Parameters[index].Value = values[index];
            if (insert.ExecuteNonQuery() != 1) throw new InvalidDataException($"{table} 行迁移失败。");
            copied++;
        }
        return copied;
    }

    private static void PreserveToolIdSequence(SqliteConnection source, SqliteTransaction snapshot,
        SqliteConnection destination, SqliteTransaction transaction)
    {
        using var read = SourceCommand(source, snapshot,
            "SELECT COALESCE(MAX(seq),0) FROM sqlite_sequence WHERE name='tools'");
        var sequence = Convert.ToInt64(read.ExecuteScalar(), CultureInfo.InvariantCulture);
        using var write = destination.CreateCommand();
        write.Transaction = transaction;
        write.CommandText = """
            UPDATE sqlite_sequence SET seq=MAX(seq,$sequence) WHERE name='tools';
            INSERT INTO sqlite_sequence(name,seq)
              SELECT 'tools',$sequence WHERE NOT EXISTS(SELECT 1 FROM sqlite_sequence WHERE name='tools');
            """;
        write.Parameters.AddWithValue("$sequence", sequence);
        write.ExecuteNonQuery();
    }

    private static double[] ReadSamples(SqliteDataReader reader, long id, int count)
    {
        if (count < 0 || reader.IsDBNull(16) || reader.GetString(16) != "f64-le" || reader.IsDBNull(17) ||
            reader.GetBytes(17, 0, null, 0, 0) != (long)count * sizeof(double))
            throw new InvalidDataException($"旧历史记录 {id} 的波形不可用或损坏，已停止迁移并保留旧库。");
        var samples = new double[count];
        // Decode without materializing an additional complete legacy BLOB.
        var buffer = new byte[8192];
        for (var offset = 0; offset < count;)
        {
            var take = Math.Min(buffer.Length / sizeof(double), count - offset);
            var bytes = take * sizeof(double);
            if (reader.GetBytes(17, (long)offset * sizeof(double), buffer, 0, bytes) != bytes)
                throw new InvalidDataException($"旧历史记录 {id} 波形读取不完整。");
            for (var index = 0; index < take; index++)
                samples[offset + index] = BitConverter.Int64BitsToDouble(
                    BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(index * sizeof(double), sizeof(double))));
            offset += take;
        }
        return samples;
    }

    private static bool SameBits(IReadOnlyList<double> expected, IReadOnlyList<double> actual)
    {
        if (expected.Count != actual.Count) return false;
        for (var index = 0; index < expected.Count; index++)
            if (BitConverter.DoubleToInt64Bits(expected[index]) != BitConverter.DoubleToInt64Bits(actual[index]))
                return false;
        return true;
    }

    private static SqliteCommand SourceCommand(SqliteConnection source, SqliteTransaction snapshot, string sql)
    {
        var command = source.CreateCommand();
        command.Transaction = snapshot;
        command.CommandText = sql;
        return command;
    }

    private static long SourceCount(SqliteConnection source, SqliteTransaction snapshot, string table)
    {
        using var command = SourceCommand(source, snapshot, $"SELECT COUNT(*) FROM {table}");
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    internal static bool SelfTest()
    {
        var root = Directory.CreateTempSubdirectory("nl-catalog-migration-").FullName;
        try
        {
            var schema = new ToolStore(Path.Combine(root, "schema"), () => { });
            schema.Initialize();
            const long toolId = 1;
            for (var channel = 0; channel < 4; channel++)
            {
                var sensor = new TorqueSensorProfile
                {
                    Channel = channel, Name = "CH" + channel, CalibrationSlope = 2.5,
                    CalibrationOffset = -1.25, ZeroRawOffset = 4
                };
                schema.SaveLegacyCalibrationForSelfTest(sensor, new[] { new CalibrationPoint
                {
                    Sequence = 1, StandardTorque = 13.75, RawValue = 10,
                    CalculatedTorque = 13.5, Error = -.25
                }});
            }
            var importDirectory = Path.Combine(root, "import");
            Directory.CreateDirectory(importDirectory);
            var legacy = Path.Combine(importDirectory, "torque.db");
            File.Copy(Path.Combine(schema.DataDirectory, "catalog.db"), legacy);
            double[] waveform = [-10.5, -0d, 0d, double.Epsilon, double.MaxValue,
                double.NegativeInfinity, BitConverter.Int64BitsToDouble(unchecked((long)0x7ff8000000000042))];
            CreateLegacyFixture(legacy, toolId, waveform);
            var originalBytes = File.ReadAllBytes(legacy);
            var imported = new ToolStore(importDirectory, () => { });
            imported.Initialize();
            var history = new HistoryShardStore(Path.Combine(imported.DataDirectory, "history"));
            var migratedHistory = history.LoadHistory();
            if (!originalBytes.AsSpan().SequenceEqual(File.ReadAllBytes(legacy)) ||
                imported.LoadTools().Single().InvertTorque != true || history.Count() != 2 ||
                migratedHistory.Any(record => record.TorqueTarget is not null ||
                    record.TorqueLowerLimit is not null || record.TorqueUpperLimit is not null) ||
                !SameBits(waveform, history.LoadSamples(41) ?? []) ||
                history.LoadSamples(42) is not { Length: 0 } ||
                !File.Exists(Path.Combine(imported.DataDirectory, "migration-report.json"))) return false;
            foreach (var sensor in imported.LoadSensors())
            {
                var multiplier = sensor.Channel < 2 ? -1 : 1;
                if (sensor.Convert(10) != 13.75 * multiplier) return false;
                var point = imported.LoadCalibrationPoints(sensor.Channel).Single();
                if (point.StandardTorque != 13.75 * multiplier || point.RawValue != 10 ||
                    point.CalculatedTorque != 13.5 * multiplier || point.Error != -.25 * multiplier ||
                    point.CalculatedTorque - point.StandardTorque != point.Error) return false;
            }
            var next = imported.SaveTool(new ToolRecord
            {
                SerialNumber = "MIGRATION-002", CalibrationDate = new DateTime(2026, 9, 4),
                CreatedAt = new DateTime(2026, 9, 4)
            });
            if (next.Id <= 500) return false;
            if (imported.LoadTools().Single(t => t.Id == next.Id).FilterWindowSize != 40) return false;
            next.FilterWindowSize = 20;
            imported.SaveTool(next);
            var reopened = new ToolStore(importDirectory, () => { });
            reopened.Initialize();
            if (reopened.LoadTools().Single(t => t.Id == next.Id).FilterWindowSize != 20) return false;
            var nextHistory = new TestRecord
            {
                StartedAt = BeijingClock.Now, EndedAt = BeijingClock.Now,
                ToolId = toolId, ToolName = "新记录", SerialNumber = "MIGRATION-001",
                TorqueTarget = 100, TorqueLowerLimit = 97, TorqueUpperLimit = 103
            };
            if (history.Add(nextHistory, []) <= 900) return false;
            var restoredHistory = history.LoadHistory().Single(record => record.Id == nextHistory.Id);
            if (restoredHistory.TorqueTarget != 100 || restoredHistory.TorqueLowerLimit != 97 ||
                restoredHistory.TorqueUpperLimit != 103) return false;
            foreach (var (name, mutation) in new[]
            {
                ("unavailable", "UPDATE test_records SET sample_encoding='unavailable' WHERE id=41"),
                ("corrupt", "UPDATE test_records SET sample_count=sample_count+1 WHERE id=41")
            })
            {
                var invalidDirectory = Path.Combine(root, name);
                Directory.CreateDirectory(invalidDirectory);
                var invalidPath = Path.Combine(invalidDirectory, "torque.db");
                File.Copy(legacy, invalidPath);
                using (var connection = FixtureConnection(invalidPath))
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = mutation;
                    command.ExecuteNonQuery();
                }
                try { new ToolStore(invalidDirectory, () => { }).Initialize(); return false; }
                catch (InvalidDataException) { }
                if (Directory.Exists(Path.Combine(invalidDirectory, "settings"))) return false;
            }
            return true;
        }
        finally { Directory.Delete(root, true); }
    }

    private static SqliteConnection FixtureConnection(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private static void CreateLegacyFixture(string path, long toolId, double[] samples)
    {
        using var connection = FixtureConnection(path);
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO tools (id,name,serial_number,type,sensor,test_mode,unit,threshold,target,tolerance,
                upper_limit,lower_limit,calibration_days,calibration_date,created_at,invert_torque)
            VALUES ($tool,'迁移测试','MIGRATION-001','数显扳手','CH0','最大值','N·m',
                20,100,3,103,97,180,'2026-09-04','2026-09-04T00:00:00+08:00',1);
            ALTER TABLE tools ADD COLUMN tool_number TEXT NOT NULL DEFAULT 'retired';
            ALTER TABLE tools ADD COLUMN angle REAL NOT NULL DEFAULT 0;
            ALTER TABLE tools ADD COLUMN torque_direction TEXT NOT NULL DEFAULT '反向';
            ALTER TABLE torque_sensors ADD COLUMN direction TEXT NOT NULL DEFAULT '+';
            UPDATE torque_sensors SET direction=CASE channel WHEN 0 THEN '-' WHEN 1 THEN '反向'
              WHEN 2 THEN '+' ELSE '负向' END;
            ALTER TABLE calibration_points ADD COLUMN direction TEXT NOT NULL DEFAULT '顺时针';
            -- The deployed editor stored signed calculated/error values, while
            -- standard_torque stayed unsigned until this migration.
            UPDATE calibration_points SET calculated_torque=-calculated_torque,error=-error
              WHERE channel IN (0,1);
            UPDATE sqlite_sequence SET seq=500 WHERE name='tools';
            CREATE TABLE test_records (
                id INTEGER PRIMARY KEY AUTOINCREMENT,tool_id INTEGER NOT NULL,tool_name TEXT NOT NULL,
                serial_number TEXT NOT NULL,started_at TEXT NOT NULL,ended_at TEXT NOT NULL,
                test_mode TEXT NOT NULL,channel INTEGER NOT NULL,sample_period_us INTEGER NOT NULL,
                sample_rate_hz REAL NOT NULL,dropped_samples INTEGER NOT NULL,result_value REAL NOT NULL,
                angle REAL NOT NULL,sample_count INTEGER NOT NULL,samples_blob BLOB NOT NULL,
                sample_encoding TEXT NOT NULL,cm REAL,cmk REAL,result TEXT NOT NULL);
            """;
        command.Parameters.AddWithValue("$tool", toolId);
        command.ExecuteNonQuery();
        var bytes = new byte[samples.Length * sizeof(double)];
        for (var index = 0; index < samples.Length; index++)
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(index * sizeof(double), sizeof(double)),
                BitConverter.DoubleToInt64Bits(samples[index]));
        command.CommandText = """
            INSERT INTO test_records VALUES
              (41,$tool,'历史快照','OLD-SERIAL','2026-09-04T01:00:00+08:00','2026-09-04T01:00:01+08:00',
               '最大值',0,1000,1000,0,12.5,0,$count,$samples,'f64-le',NULL,NULL,'合格'),
              (42,$tool,'空波形','OLD-SERIAL','2026-09-04T02:00:00+08:00','2026-09-04T02:00:01+08:00',
               '最大值',0,1000,1000,0,0,0,0,X'','f64-le',NULL,NULL,'未判定');
            """;
        command.Parameters.AddWithValue("$count", samples.Length);
        command.Parameters.Add("$samples", SqliteType.Blob).Value = bytes;
        command.ExecuteNonQuery();
        command.Parameters.Clear();
        command.CommandText = "UPDATE sqlite_sequence SET seq=900 WHERE name='test_records'";
        command.ExecuteNonQuery();
    }
}
