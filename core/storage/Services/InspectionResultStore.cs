using System.Text.Json;
using Microsoft.Data.Sqlite;
using Nl.Torque.Models;

namespace Nl.Torque.Services;

public sealed record InspectionExportRow(string ToolName, string SerialNumber, string ToolType,
    double Target, double[] Measurements, string Mode, string Sensor, string ProductionLine, DateTime? CreatedAt,
    long Id = 0, DateTimeOffset? InspectedAt = null, double Lower = 0, double Upper = 0,
    double? AngleTargetDegrees = null, double? AngleTolerancePercent = null, double?[]? MeasurementAngles = null,
    string[]? MeasurementKeys = null, long ToolId = 0);

/// <summary>Stores completed daily inspections separately from measurement history.</summary>
public sealed class InspectionResultStore(string directory)
{
    private readonly string path = Path.Combine(Path.GetFullPath(directory), "inspection-results.db");

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate }.ToString());
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS inspection_results (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                tool_id INTEGER NOT NULL, tool_name TEXT NOT NULL, serial_number TEXT NOT NULL,
                tool_type TEXT NOT NULL, sensor TEXT NOT NULL, production_line TEXT NOT NULL,
                inspected_at TEXT NOT NULL, target REAL NOT NULL, lower_limit REAL NOT NULL,
                upper_limit REAL NOT NULL, result TEXT NOT NULL CHECK(result IN ('OK','NOK')),
                measurements_json TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_inspection_time ON inspection_results(inspected_at DESC, id DESC);
            """;
        command.ExecuteNonQuery();
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var info = connection.CreateCommand())
        {
            info.Transaction = transaction;
            info.CommandText = "PRAGMA table_info(inspection_results)";
            using var reader = info.ExecuteReader();
            while (reader.Read()) columns.Add(reader.GetString(1));
        }
        foreach (var (name, type) in new[]
        {
            ("measurement_mode", "TEXT"), ("tool_created_at", "TEXT"), ("attempt_count", "INTEGER"),
            ("angle_target_deg", "REAL"), ("angle_tolerance_percent", "REAL"), ("measurement_angles_json", "TEXT"),
            ("measurement_keys_json", "TEXT"), ("judged_results_json", "TEXT")
        })
        {
            if (columns.Contains(name)) continue;
            using var alter = connection.CreateCommand();
            alter.Transaction = transaction;
            alter.CommandText = $"ALTER TABLE inspection_results ADD COLUMN {name} {type}";
            alter.ExecuteNonQuery();
        }
        transaction.Commit();
        return connection;
    }

    internal void DeleteForTool(long toolId)
    {
        if (!File.Exists(path)) return;
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM inspection_results WHERE tool_id=$id";
        command.Parameters.AddWithValue("$id", toolId);
        command.ExecuteNonQuery();
    }

    public object ReadToday(long toolId)
    {
        if (toolId <= 0) throw new ArgumentException("工具编号无效。");
        using var connection = Open();
        using var command = connection.CreateCommand();
        var today = new DateTimeOffset(BeijingClock.Today, TimeSpan.FromHours(8));
        command.CommandText = "SELECT measurements_json, lower_limit, upper_limit, attempt_count, measurement_angles_json, angle_target_deg, angle_tolerance_percent, judged_results_json, result, id FROM inspection_results WHERE tool_id=$id AND inspected_at >= $from AND inspected_at < $before ORDER BY inspected_at DESC,id DESC LIMIT 1";
        command.Parameters.AddWithValue("$id", toolId);
        command.Parameters.AddWithValue("$from", today.ToUniversalTime().ToString("O"));
        command.Parameters.AddWithValue("$before", today.AddDays(1).ToUniversalTime().ToString("O"));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return new { passed = false, attempts = 0, successes = 0 };
        var values = JsonSerializer.Deserialize<double[]>(reader.GetString(0)) ?? [];
        var lower = reader.GetDouble(1); var upper = reader.GetDouble(2);
        var hasJudgements = !reader.IsDBNull(7);
        var judged = hasJudgements ? JsonSerializer.Deserialize<string[]>(reader.GetString(7)) : null;
        var ok = reader.GetString(8) == "OK";
        // The v3 writer retained only three passing values in an OK row, even after failed attempts.
        var trusted = ok && values.Length == 3 && values.All(double.IsFinite) &&
            (!hasJudgements || judged is { Length: 3 } && judged.All(result => result == "合格"));
        var successes = trusted ? 3 : hasJudgements ? 0 : values.Count(v => TorqueJudgement.IsWithinLimits(v, lower, upper, 0));
        var state = trusted ? DailyInspectionState.Passed : hasJudgements ? DailyInspectionState.InProgress : DailyInspectionRule.Evaluate(values, lower, upper);
        var angles = reader.IsDBNull(4) ? null : JsonSerializer.Deserialize<double?[]>(reader.GetString(4));
        return new
        {
            passed = ok && state == DailyInspectionState.Passed,
            attempts = reader.IsDBNull(3) ? values.Length : reader.GetInt32(3),
            successes,
            recentMeasurements = trusted ? values.Select((value, index) => new
            {
                value, historyId = reader.GetInt64(9), measurementIndex = index + 1, result = "合格",
                measuredAngleDegrees = angles?.ElementAtOrDefault(index)
            }).ToArray() : [],
            value = values.Length > 0 ? values[^1] : (double?)null,
            measuredAngleDegrees = angles is not null && angles.Length == values.Length && angles.Length > 0 ? angles[^1] : null,
            angleTargetDegrees = reader.IsDBNull(5) ? (double?)null : reader.GetDouble(5),
            angleTolerancePercent = reader.IsDBNull(6) ? (double?)null : reader.GetDouble(6)
        };
    }

    public IReadOnlyList<InspectionExportRow> LoadPassedForDate(DateTime date)
    {
        var from = new DateTimeOffset(DateTime.SpecifyKind(date.Date, DateTimeKind.Unspecified), BeijingClock.Offset);
        return QueryPassed(from, from.AddDays(1));
    }

    public IReadOnlyList<string> ProductionLines()
    {
        if (!File.Exists(path)) return [];
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='inspection_results'";
        if (command.ExecuteScalar() is null) return [];
        command.CommandText = "SELECT DISTINCT production_line FROM inspection_results WHERE result='OK' AND trim(production_line)<>'' ORDER BY production_line";
        using var reader = command.ExecuteReader();
        var lines = new List<string>();
        while (reader.Read()) lines.Add(reader.GetString(0));
        return lines;
    }

    public IReadOnlyList<InspectionExportRow> QueryPassed(DateTimeOffset? from = null, DateTimeOffset? before = null,
        string search = "", string type = "", string line = "", long? recordId = null)
    {
        if (search.Length > 128 || type.Length > 128 || line.Length > 128 ||
            (from.HasValue && before.HasValue && from >= before)) throw new ArgumentException("筛选条件无效。");
        if (recordId.HasValue && recordId <= 0) throw new ArgumentException("记录编号无效。");
        if (!File.Exists(path)) return [];
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
        connection.Open();
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var info = connection.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(inspection_results)";
            using var columnReader = info.ExecuteReader();
            while (columnReader.Read()) columns.Add(columnReader.GetString(1));
        }
        if (columns.Count == 0) return [];
        string Optional(string name) => columns.Contains(name) ? name : "NULL";
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT tool_name,serial_number,tool_type,target,measurements_json,lower_limit,upper_limit,
                {Optional("measurement_mode")},sensor,production_line,{Optional("tool_created_at")},id,inspected_at,{Optional("angle_target_deg")},{Optional("angle_tolerance_percent")},
                {Optional("measurement_angles_json")},{Optional("measurement_keys_json")},{Optional("judged_results_json")},tool_id
            FROM inspection_results WHERE result='OK'
                AND ($id IS NULL OR id=$id)
                AND ($from IS NULL OR inspected_at >= $from) AND ($before IS NULL OR inspected_at < $before)
                AND ($search='' OR instr(lower(tool_name),lower($search))>0 OR instr(lower(serial_number),lower($search))>0)
                AND ($type='' OR tool_type=$type) AND ($line='' OR production_line=$line)
            ORDER BY inspected_at,id
            """;
        command.Parameters.AddWithValue("$id", (object?)recordId ?? DBNull.Value);
        command.Parameters.AddWithValue("$from", (object?)from?.ToUniversalTime().ToString("O") ?? DBNull.Value);
        command.Parameters.AddWithValue("$before", (object?)before?.ToUniversalTime().ToString("O") ?? DBNull.Value);
        command.Parameters.AddWithValue("$search", search.Trim());
        command.Parameters.AddWithValue("$type", type.Trim());
        command.Parameters.AddWithValue("$line", line.Trim());
        using var reader = command.ExecuteReader();
        var rows = new List<InspectionExportRow>();
        while (reader.Read())
        {
            var lower = reader.GetDouble(5); var upper = reader.GetDouble(6);
            if (!double.IsFinite(lower) || !double.IsFinite(upper) || lower > upper) continue;
            // The v3 writer saved only the three qualified values, even when there were more attempts.
            // Older rows containing more than three values may include failures and require strict filtering.
            var measurements = JsonSerializer.Deserialize<double[]>(reader.GetString(4)) ?? [];
            var hasJudgements = !reader.IsDBNull(17);
            var judged = hasJudgements ? JsonSerializer.Deserialize<string[]>(reader.GetString(17)) : null;
            var trusted = measurements.Length == 3 && measurements.All(double.IsFinite) &&
                (!hasJudgements || judged is { Length: 3 } && judged.All(result => result == "合格"));
            if (hasJudgements && !trusted) continue;
            var qualified = trusted ? new[] { 0, 1, 2 } : Enumerable.Range(0, measurements.Length)
                .Where(i => TorqueJudgement.IsWithinLimits(measurements[i], lower, upper, 0))
                .Take(3).ToArray();
            if (qualified.Length != 3) continue;
            var values = qualified.Select(i => measurements[i]).ToArray();
            var angles = reader.IsDBNull(15) ? null : JsonSerializer.Deserialize<double?[]>(reader.GetString(15));
            var keys = reader.IsDBNull(16) ? null : JsonSerializer.Deserialize<string[]>(reader.GetString(16));
            rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetDouble(3), values,
                reader.IsDBNull(7) ? "--" : reader.GetString(7), reader.GetString(8), reader.GetString(9),
                reader.IsDBNull(10) ? null : BeijingClock.Parse(reader.GetString(10)).DateTime,
                reader.GetInt64(11), DateTimeOffset.Parse(reader.GetString(12)), lower, upper,
                reader.IsDBNull(13) ? null : reader.GetDouble(13), reader.IsDBNull(14) ? null : reader.GetDouble(14),
                angles is null ? null : qualified.Select(i => angles.ElementAtOrDefault(i)).ToArray(),
                keys is null ? null : qualified.Select(i => keys.ElementAtOrDefault(i)!).ToArray(), reader.GetInt64(18)));
        }
        return rows;
    }

    public long SaveCompletedJudged(ToolRecord tool, IReadOnlyList<TestRecord> records, DateTimeOffset time, int attempts)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count != 3 || records.Any(record => record is null || record.ToolId != tool.Id ||
            string.IsNullOrWhiteSpace(record.RecordingKey) || record.Result != "合格" ||
            DailyInspectionRule.Judge(DailyInspectionRule.Snapshot(tool, record)) != "合格") ||
            records.Select(record => record.RecordingKey).Distinct(StringComparer.Ordinal).Count() != 3)
            throw new ArgumentException("点检必须包含三次有效合格结果。");
        return Save(tool, records.Select(record => Math.Abs(record.ResultValue)).ToArray(), time, attempts,
            records.Select(record => record.MeasuredAngleDegrees).ToArray(),
            records.Select(record => record.RecordingKey).ToArray(), ["合格", "合格", "合格"]);
    }

    public long SaveCompleted(ToolRecord tool, IReadOnlyList<double> values, DateTimeOffset time, int? attempts = null,
        IReadOnlyList<double?>? measurementAngles = null, IReadOnlyList<string>? measurementKeys = null) =>
        Save(tool, values, time, attempts, measurementAngles, measurementKeys, null);

    private long Save(ToolRecord tool, IReadOnlyList<double> values, DateTimeOffset time, int? attempts,
        IReadOnlyList<double?>? measurementAngles, IReadOnlyList<string>? measurementKeys, string[]? judgedResults)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(values);
        if (tool.Id <= 0 || !tool.InspectionEnabled || tool.IsPulseTool || string.IsNullOrWhiteSpace(tool.ProductionLine))
            throw new ArgumentException("请选择已配置产线的点检工具。");
        if (attempts.HasValue && attempts.Value < values.Count) throw new ArgumentException("点检次数无效。");
        if (measurementAngles is not null && measurementAngles.Count != values.Count)
            throw new ArgumentException("点检角度数量须与测量次数对应。");
        if (measurementKeys is not null && measurementKeys.Count != values.Count)
            throw new ArgumentException("点检记录标识数量须与测量次数对应。");
        if (judgedResults is null && DailyInspectionRule.Evaluate(values, tool.LowerLimit, tool.UpperLimit) != DailyInspectionState.Passed)
            throw new ArgumentException("点检尚未完成，不能保存结果。");
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO inspection_results(tool_id,tool_name,serial_number,tool_type,sensor,production_line,
                inspected_at,target,lower_limit,upper_limit,result,measurements_json,measurement_mode,tool_created_at,attempt_count,
                angle_target_deg,angle_tolerance_percent,measurement_angles_json,measurement_keys_json,judged_results_json)
            VALUES($id,$name,$serial,$type,$sensor,$line,$time,$target,$lower,$upper,$result,$measurements,$mode,$created,$attempts,
                $angleTarget,$angleTolerance,$measurementAngles,$measurementKeys,$judgedResults);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$id", tool.Id);
        command.Parameters.AddWithValue("$name", tool.Name);
        command.Parameters.AddWithValue("$serial", tool.SerialNumber);
        command.Parameters.AddWithValue("$type", tool.Type);
        command.Parameters.AddWithValue("$sensor", tool.Sensor);
        command.Parameters.AddWithValue("$line", tool.ProductionLine);
        command.Parameters.AddWithValue("$time", time.ToUniversalTime().ToString("O"));
        command.Parameters.AddWithValue("$target", TorqueUnits.Significant(tool.Target));
        command.Parameters.AddWithValue("$lower", TorqueUnits.Significant(tool.LowerLimit));
        command.Parameters.AddWithValue("$upper", TorqueUnits.Significant(tool.UpperLimit));
        command.Parameters.AddWithValue("$result", "OK");
        var qualified = Enumerable.Range(0, values.Count)
            .Where(i => judgedResults is not null || TorqueJudgement.IsWithinLimits(values[i], tool.LowerLimit, tool.UpperLimit, 0)).ToArray();
        command.Parameters.AddWithValue("$judgedResults", judgedResults is null ? DBNull.Value : JsonSerializer.Serialize(judgedResults));
        command.Parameters.AddWithValue("$measurements", JsonSerializer.Serialize(qualified.Select(i => TorqueUnits.Significant(values[i]))));
        var angles = measurementAngles is null ? null : qualified.Select(i =>
            measurementAngles[i] is double angle && double.IsFinite(angle) ? TorqueUnits.Significant(angle) : (double?)null).ToArray();
        command.Parameters.AddWithValue("$measurementAngles", angles?.Any(angle => angle.HasValue) == true
            ? JsonSerializer.Serialize(angles) : DBNull.Value);
        command.Parameters.AddWithValue("$measurementKeys", measurementKeys is { Count: > 0 }
            ? JsonSerializer.Serialize(qualified.Select(i => measurementKeys[i])) : DBNull.Value);
        command.Parameters.AddWithValue("$mode", tool.TestMode);
        command.Parameters.AddWithValue("$created", BeijingClock.ToIsoString(tool.CreatedAt));
        command.Parameters.AddWithValue("$attempts", attempts ?? values.Count);
        command.Parameters.AddWithValue("$angleTarget", (object?)TorqueUnits.Significant(tool.AngleTargetDegrees) ?? DBNull.Value);
        command.Parameters.AddWithValue("$angleTolerance", (object?)tool.AngleTolerancePercent ?? DBNull.Value);
        return Convert.ToInt64(command.ExecuteScalar());
    }
}
