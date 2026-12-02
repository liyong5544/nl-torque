using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nl.Torque.Services;

/// <summary>Stores aligned torque and encoder samples in one measurement database.</summary>
public sealed class MeasurementCurveStore(string directory)
{
    private readonly string path = Path.Combine(Path.GetFullPath(directory), "measurement-curves.db");

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS angle_curves (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                category TEXT NOT NULL,
                reference_id INTEGER NOT NULL,
                recording_key TEXT NOT NULL,
                torque_samples_json TEXT NOT NULL,
                angle_samples_json TEXT NOT NULL,
                sample_rate_hz REAL NOT NULL,
                created_at TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ux_angle_curve_key ON angle_curves(category, recording_key);
            CREATE INDEX IF NOT EXISTS ix_angle_curve_reference ON angle_curves(category, reference_id);
            """;
        command.ExecuteNonQuery();
        return connection;
    }

    public void SaveTorque(long referenceId, string recordingKey, IReadOnlyList<double> torqueSamples,
        IReadOnlyList<double?> angleSamples, double sampleRateHz, DateTimeOffset createdAt)
        => Save("torque", referenceId, recordingKey, torqueSamples, angleSamples, sampleRateHz, createdAt);

    public void SaveInspection(long referenceId, string recordingKey, IReadOnlyList<double> torqueSamples,
        IReadOnlyList<double?> angleSamples, double sampleRateHz, DateTimeOffset createdAt)
        => Save("inspection", referenceId, recordingKey, torqueSamples, angleSamples, sampleRateHz, createdAt);

    private void Save(string category, long referenceId, string recordingKey, IReadOnlyList<double> torqueSamples,
        IReadOnlyList<double?> angleSamples, double sampleRateHz, DateTimeOffset createdAt)
    {
        if (string.IsNullOrWhiteSpace(recordingKey) || torqueSamples.Count != angleSamples.Count)
            throw new ArgumentException("扭矩和角度曲线长度不一致。");
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO angle_curves(category,reference_id,recording_key,torque_samples_json,angle_samples_json,sample_rate_hz,created_at)
            VALUES($category,$reference,$key,$torque,$angle,$rate,$created)
            ON CONFLICT(category,recording_key) DO UPDATE SET
                reference_id=excluded.reference_id, torque_samples_json=excluded.torque_samples_json,
                angle_samples_json=excluded.angle_samples_json, sample_rate_hz=excluded.sample_rate_hz,
                created_at=excluded.created_at
            """;
        command.Parameters.AddWithValue("$category", category);
        command.Parameters.AddWithValue("$reference", referenceId);
        command.Parameters.AddWithValue("$key", recordingKey);
        command.Parameters.AddWithValue("$torque", JsonSerializer.Serialize(torqueSamples.Select(value => Math.Round(value, 3))));
        command.Parameters.AddWithValue("$angle", JsonSerializer.Serialize(angleSamples.Select(value => value.HasValue ? Math.Round(value.Value, 3) : (double?)null)));
        command.Parameters.AddWithValue("$rate", double.IsFinite(sampleRateHz) && sampleRateHz > 0 ? sampleRateHz : 0);
        command.Parameters.AddWithValue("$created", createdAt.ToUniversalTime().ToString("O"));
        command.ExecuteNonQuery();
    }

    private SqliteConnection? OpenRead()
    {
        if (!File.Exists(path)) return null;
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='angle_curves'";
        if (command.ExecuteScalar() is not null) return connection;
        connection.Dispose();
        return null;
    }

    public IReadOnlyList<MeasurementCurveRecord> QueryTorque(IReadOnlyList<long> ids)
        => Query("torque", ids, byReference: true);

    public IReadOnlyList<MeasurementCurveRecord> QueryInspection(IReadOnlyList<string> recordingKeys)
        => Query("inspection", recordingKeys, byReference: false);

    private IReadOnlyList<MeasurementCurveRecord> Query(string category, IReadOnlyList<long> ids, bool byReference)
    {
        if (ids.Count == 0) return [];
        using var connection = OpenRead();
        if (connection is null) return [];
        using var command = connection.CreateCommand();
        var parameters = new List<string>();
        for (var i = 0; i < ids.Count; i++)
        {
            var name = "$p" + i;
            parameters.Add(name);
            command.Parameters.AddWithValue(name, ids[i]);
        }
        command.CommandText = $"SELECT reference_id,recording_key,torque_samples_json,angle_samples_json,sample_rate_hz,created_at FROM angle_curves WHERE category=$category AND {(byReference ? "reference_id" : "id")} IN ({string.Join(',', parameters)}) ORDER BY id";
        command.Parameters.AddWithValue("$category", category);
        return Read(command);
    }

    private IReadOnlyList<MeasurementCurveRecord> Query(string category, IReadOnlyList<string> keys, bool byReference)
    {
        if (keys.Count == 0) return [];
        using var connection = OpenRead();
        if (connection is null) return [];
        using var command = connection.CreateCommand();
        var parameters = new List<string>();
        for (var i = 0; i < keys.Count; i++)
        {
            var name = "$p" + i;
            parameters.Add(name);
            command.Parameters.AddWithValue(name, keys[i]);
        }
        command.CommandText = $"SELECT reference_id,recording_key,torque_samples_json,angle_samples_json,sample_rate_hz,created_at FROM angle_curves WHERE category=$category AND recording_key IN ({string.Join(',', parameters)}) ORDER BY id";
        command.Parameters.AddWithValue("$category", category);
        return Read(command);
    }

    private static IReadOnlyList<MeasurementCurveRecord> Read(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var rows = new List<MeasurementCurveRecord>();
        while (reader.Read())
        {
            var torque = JsonSerializer.Deserialize<double[]>(reader.GetString(2)) ?? [];
            var angle = JsonSerializer.Deserialize<double?[]>(reader.GetString(3)) ?? [];
            rows.Add(new(reader.GetInt64(0), reader.GetString(1), torque, angle,
                reader.GetDouble(4), DateTimeOffset.Parse(reader.GetString(5))));
        }
        return rows;
    }
}

public sealed record MeasurementCurveRecord(long ReferenceId, string RecordingKey, double[] TorqueSamples,
    double?[] AngleSamples, double SampleRateHz, DateTimeOffset CreatedAt);
