using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Nl.Torque.Models;
using Nl.Torque.Services;

/// <summary>Isolated storage checks. Never reads or changes the user's production data.</summary>
internal static class HistoryShardStoreSelfTest
{
    public static void Run()
    {
        const long cap = 98_304;
        var directory = Path.Combine(Path.GetTempPath(), "nl-history-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new HistoryShardStore(directory, cap);
            store.Initialize();
            var points = Enumerable.Range(0, 41_003).Select(i => Math.Sin(i / 71.0) * 100).ToArray();
            points[0] = -0.0;
            points[1] = double.PositiveInfinity;
            points[2] = BitConverter.Int64BitsToDouble(unchecked((long)0x7ff8000000000001UL));
            var started = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(8));
            TestRecord Record(string name, long tool = 7) => new()
            {
                ToolId = tool, ToolName = name, SerialNumber = "SN_100%",
                StartedAt = started, EndedAt = started.AddSeconds(2), Channel = 1,
                SampleRateHz = 1000, SamplePeriodMicroseconds = 1000,
                ResultValue = 12.5, Cm = 1.4, Cmk = 1.1, Result = "合格"
            };
            var large = Record("large-waveform");
            var firstId = store.Add(large, points);
            Assert(Directory.GetFiles(directory, "history-*.db").Length > 1, "oversized record spans files");
            Assert(large.SampleCount == points.Length, "actual sample count retained");
            AssertSamples(store.LoadSamples(firstId), points);
            var imported = Record("imported", 8);
            imported.Id = 9000;
            Assert(store.Import(imported, new[] { 1.0, 2.0 }) == 9000, "import ID preserved");
            var empty = Record("empty");
            Assert(store.Add(empty, Array.Empty<double>()) > imported.Id, "global IDs advance past import");
            Assert(store.LoadSamples(empty.Id)?.Length == 0, "empty waveform is not missing");
            Assert(store.Count() == 3 && store.Count(7) == 2, "count filtering");
            Assert(store.Query(search: "100%").Count == 3, "literal wildcard search");
            Assert(store.Query(search: "large").Single().Id == firstId, "name filtering");
            var ordered = store.LoadHistory().Select(record => record.Id).ToArray();
            Assert(ordered.SequenceEqual(new[] { empty.Id, imported.Id, firstId }), "stable tie ordering");
            Assert(store.Query(offset: 1, limit: 1).Single().Id == imported.Id, "cross-file pagination");
            Assert(store.Count(result: "合格", startedFrom: started, startedBefore: started.AddTicks(1)) == 3,
                "result and inclusive/exclusive time filtering");
            Assert(store.Query(result: "不合格").Count == 0 && store.Count(startedBefore: started) == 0,
                "result/date exclusion");
            VerifyFileLimits(store, directory, cap);
            AssertSamples(store.LoadSamples(firstId), points);
            var writeFailed = false;
            try { store.Add(Record("interrupted-write"), new FailingSamples()); }
            catch (IOException) { writeFailed = true; }
            Assert(writeFailed && store.Count() == 3, "failed chunk write is never visible");

            // A cleanup failure occurs AFTER the owner's durable visibility commit.
            // The caller receives an accurate count, and reopen finishes the cleanup.
            var partiallyDeleted = Record("partial-delete");
            store.Add(partiallyDeleted, new[] { 9.0 });
            SetDeleteFailureTrigger(directory, partiallyDeleted.Id, create: true);
            var partialCount = -1;
            try { store.Delete(new[] { partiallyDeleted.Id }); }
            catch (HistoryDeleteException error) { partialCount = error.DeletedCount; }
            Assert(partialCount == 1 && !store.Contains(partiallyDeleted.Id) && store.Count() == 3,
                "delete failure reports records already hidden");
            SetDeleteFailureTrigger(directory, partiallyDeleted.Id, create: false);

            store = new HistoryShardStore(directory, cap);
            store.Initialize();
            AssertSamples(store.LoadSamples(firstId), points);
            Assert(store.Delete(new[] { firstId, firstId, -1L }) == 1, "actual delete count");
            Assert(store.Count() == 2 && store.LoadSamples(firstId) is null, "delete hides waveform and metadata");
            store = new HistoryShardStore(directory, cap);
            store.Initialize();
            Assert(!store.Contains(firstId) && store.Count() == 2, "deletion survives reopen");

            // Simulate interruption after pending chunks or after deletion's visibility
            // commit. Recovery must hide both records and reclaim every remaining chunk.
            SetTestState(directory, imported.Id, "P");
            SetTestState(directory, empty.Id, "D");
            store = new HistoryShardStore(directory, cap);
            store.Initialize();
            Assert(store.Count() == 0, "interrupted operations never publish partial data");
            foreach (var path in Directory.GetFiles(directory, "history-*.db"))
            {
                using var connection = TestOpen(path);
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM sample_chunks";
                Assert(Convert.ToInt64(command.ExecuteScalar()) == 0, "orphan chunks cleaned");
                command.CommandText = "PRAGMA integrity_check";
                Assert((string?)command.ExecuteScalar() == "ok", "SQLite integrity");
                Assert(new FileInfo(path).Length <= cap, "hard file byte limit");
            }
            var last = Record("after-recovery");
            Assert(store.Add(last, new[] { 5.0 }) > partiallyDeleted.Id, "tombstones reserve IDs across reopen");
            var duplicateRejected = false;
            try { store.Import(imported, Array.Empty<double>()); }
            catch (InvalidOperationException) { duplicateRejected = true; }
            Assert(duplicateRejected, "deleted IDs cannot collide with imports");
            foreach (var path in Directory.GetFiles(directory, "history-*.db"))
                Assert(new FileInfo(path).Length <= cap, "file cap after recovery and append");
            RunSnapshotChecks(Path.Combine(directory, "snapshot-checks"));
            RunReceiptChecks(Path.Combine(directory, "receipt-checks"));
            RunJudgementContextChecks(Path.Combine(directory, "judgement-context-checks"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // Verify the limits applied by the store's own connection, including its per-connection pragmas.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Open")]
    private static extern SqliteConnection OpenStoreShard(HistoryShardStore store, string path);

    private static void VerifyFileLimits(HistoryShardStore store, string directory, long cap)
    {
        foreach (var path in Directory.EnumerateFiles(directory, "history-*.db"))
        {
            using var connection = OpenStoreShard(store, path);
            using var command = connection.CreateCommand();
            using (var transaction = connection.BeginTransaction())
            {
                command.Transaction = transaction;
                command.CommandText = "UPDATE sample_chunks SET samples=zeroblob(length(samples))";
                command.ExecuteNonQuery();
                command.CommandText = "UPDATE history_records SET result='测试'";
                command.ExecuteNonQuery();
                var journal = path + "-journal";
                if (File.Exists(journal) && new FileInfo(journal).Length > cap)
                    throw new InvalidOperationException("History self-test: active journal exceeded file cap.");
                transaction.Rollback();
            }
            command.Transaction = null;
            var fullRejected = false;
            try
            {
                command.CommandText = """
                    INSERT INTO sample_chunks(record_id,sequence,sample_offset,sample_count,samples)
                    VALUES(-1,0,0,0,zeroblob($bytes))
                    """;
                command.Parameters.AddWithValue("$bytes", cap * 2);
                command.ExecuteNonQuery();
            }
            catch (SqliteException error) when (error.SqliteErrorCode == 13) { fullRejected = true; }
            if (!fullRejected || new FileInfo(path).Length > cap)
                throw new InvalidOperationException("History self-test: SQLite did not enforce the file cap.");
        }
    }

    private static SqliteConnection TestOpen(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static void RunReceiptChecks(string directory)
    {
        const long cap = 65_536;
        TestRecord Record() => new()
        {
            ToolId = 42, ToolName = "receipt-test", SerialNumber = "PULSE-TEST",
            StartedAt = DateTimeOffset.UnixEpoch, EndedAt = DateTimeOffset.UnixEpoch,
            TestMode = "油压脉冲", Result = "已记录"
        };
        var store = new HistoryShardStore(directory, cap);
        store.Initialize();
        var waveform = Enumerable.Range(0, 41_003).Select(index => index / 8.0).ToArray();
        var id = store.AddOnce(Record(), waveform, "committed-before-inbox-ack");
        Assert(Directory.GetFiles(directory, "history-*.db").Length > 1, "receipt waveform crosses capped shards");
        store = new HistoryShardStore(directory, cap);
        store.Initialize();
        Assert(store.AddOnce(Record(), waveform, "committed-before-inbox-ack") == id && store.Count() == 1,
            "receipt replay after commit does not duplicate");
        AssertSamples(store.LoadSamples(id), waveform);
        store.Delete(new[] { id });
        Assert(store.AddOnce(Record(), waveform, "committed-before-inbox-ack") == id && store.Count() == 0,
            "receipt replay never revives user-deleted records");
        try { store.AddOnce(Record(), new FailingSamples(), "failed-waveform"); }
        catch (IOException) { }
        store = new HistoryShardStore(directory, cap);
        store.Initialize();
        store.AddOnce(Record(), new[] { 77.0 }, "failed-waveform");
        Assert(store.Count() == 1, "incomplete receipt retries after reopen");

        var pendingId = store.AddOnce(Record(), new[] { 4.0, 5.0 }, "pending-interruption");
        foreach (var path in Directory.GetFiles(directory, "history-*.db"))
        {
            using var connection = TestOpen(path);
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE history_records SET record_state='P' WHERE id=$id; " +
                "UPDATE history_receipts SET committed=0 WHERE record_id=$id";
            command.Parameters.AddWithValue("$id", pendingId);
            command.ExecuteNonQuery();
        }
        store = new HistoryShardStore(directory, cap);
        store.Initialize();
        var retriedId = store.AddOnce(Record(), new[] { 4.0, 5.0 }, "pending-interruption");
        Assert(retriedId != pendingId && store.Count() == 2, "pre-publication interruption preserves one eventual record");
        VerifyFileLimits(store, directory, cap);

        var fullDirectory = Path.Combine(directory, "full-legacy-shard");
        var fullStore = new HistoryShardStore(fullDirectory, cap);
        fullStore.Initialize();
        var oldPulseId = fullStore.Add(Record(), new[] { 3.0 });
        var fullPath = Directory.GetFiles(fullDirectory, "history-*.db").Single();
        using (var connection = TestOpen(fullPath))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA max_page_count=15; DROP TABLE history_receipts; " +
                "ALTER TABLE history_records DROP COLUMN pulse_lower_limit; " +
                "ALTER TABLE history_records DROP COLUMN pulse_upper_limit";
            command.ExecuteNonQuery();
            for (var index = 0; index < 32; index++)
            {
                command.CommandText = $"CREATE TABLE selftest_padding_{index}(value INTEGER)";
                try { command.ExecuteNonQuery(); }
                catch (SqliteException exception) when (exception.SqliteErrorCode == 13) { break; }
            }
        }
        fullStore = new HistoryShardStore(fullDirectory, cap);
        fullStore.Initialize();
        var snapshotted = Record();
        snapshotted.PulseLowerLimit = 20;
        snapshotted.PulseUpperLimit = 24;
        var newPulseId = fullStore.AddOnce(snapshotted, new[] { 8.0 }, "full-legacy-roll");
        Assert(Directory.GetFiles(fullDirectory, "history-*.db").Length >= 2 && fullStore.Count() == 2,
            "full legacy shard rolls without raising its cap for receipt schema");
        Assert(fullStore.Query().Single(record => record.Id == oldPulseId).PulseLowerLimit is null &&
            fullStore.Query().Single(record => record.Id == newPulseId).PulseLowerLimit == 20,
            "full legacy shard keeps unknown old snapshots and preserves new snapshots when rolling");
        foreach (var path in Directory.EnumerateFiles(directory, "*.db", SearchOption.AllDirectories))
            Assert(new FileInfo(path).Length <= cap, "receipt shards obey hard byte limits");
    }

    private static void RunSnapshotChecks(string directory)
    {
        const long cap = 65_536;
        var store = new HistoryShardStore(directory, cap);
        store.Initialize();
        var old = new TestRecord
        {
            ToolId = 1, ToolName = "old-pulse", TestMode = ToolRecord.PulseToolType,
            StartedAt = DateTimeOffset.UnixEpoch, EndedAt = DateTimeOffset.UnixEpoch,
            ResultValue = 22, Result = "已记录", TestOrigin = TestRecord.ManualOrigin
        };
        store.Add(old, new[] { 22.0 });
        var path = Directory.GetFiles(directory, "history-*.db").Single();
        using (var connection = TestOpen(path))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE history_records DROP COLUMN pulse_lower_limit; " +
                "ALTER TABLE history_records DROP COLUMN pulse_upper_limit; " +
                "ALTER TABLE history_records DROP COLUMN torque_target; " +
                "ALTER TABLE history_records DROP COLUMN torque_lower_limit; " +
                "ALTER TABLE history_records DROP COLUMN torque_upper_limit; " +
                "ALTER TABLE history_records DROP COLUMN test_origin";
            command.ExecuteNonQuery();
        }
        // The active instance deliberately sees a pre-upgrade schema, exercising
        // the read-only NULL projection also used for a physically full old shard.
        var legacy = store.Query().Single();
        Assert(legacy.PulseWithinLimits is null && legacy.TorqueTarget is null &&
            legacy.TorqueLowerLimit is null && legacy.TorqueUpperLimit is null &&
            legacy.TestOrigin is null && !legacy.IsAutomaticTest,
            "old schema query projects null snapshots");
        store = new HistoryShardStore(directory, cap);
        store.Initialize();
        legacy = store.Query().Single();
        Assert(legacy.PulseLowerLimit is null && !legacy.HasPulseLimits &&
            legacy.TorqueTarget is null && legacy.TorqueLowerLimit is null &&
            legacy.TorqueUpperLimit is null && legacy.TestOrigin is null &&
            !legacy.IsAutomaticTest,
            "nullable schema upgrade does not invent historic limits");
        var currentPulse = new TestRecord
        {
            ToolId = 1, ToolName = "new-pulse", TestMode = ToolRecord.PulseToolType,
            StartedAt = DateTimeOffset.UnixEpoch, EndedAt = DateTimeOffset.UnixEpoch,
            ResultValue = 22, PulseLowerLimit = 20, PulseUpperLimit = 24, Result = "合格",
            TestOrigin = TestRecord.PulseOrigin
        };
        store.AddOnce(currentPulse, new[] { 22.0 }, "pulse-snapshot-schema-upgrade");
        var currentTorque = new TestRecord
        {
            ToolId = 2, ToolName = "new-torque", TestMode = "最大值",
            StartedAt = DateTimeOffset.UnixEpoch, EndedAt = DateTimeOffset.UnixEpoch,
            ResultValue = 101, TorqueTarget = 101.25, TorqueLowerLimit = 97.125,
            TorqueUpperLimit = 103.875, Result = "合格",
            TestOrigin = TestRecord.AutomaticOrigin
        };
        store.Add(currentTorque, new[] { 101.0 });
        store = new HistoryShardStore(directory, cap);
        store.Initialize();
        var records = store.Query();
        var restoredPulse = records.Single(record => record.Id == currentPulse.Id);
        var restoredTorque = records.Single(record => record.Id == currentTorque.Id);
        Assert(restoredPulse.PulseWithinLimits == true &&
            restoredPulse.TestOrigin == TestRecord.PulseOrigin && !restoredPulse.IsAutomaticTest &&
            records.Single(record => record.Id == old.Id).PulseWithinLimits is null &&
            restoredTorque.TorqueTarget == 101.25 && restoredTorque.TorqueLowerLimit == 97.125 &&
            restoredTorque.TorqueUpperLimit == 103.875 && restoredTorque.IsAutomaticTest,
            "snapshots and test origins survive reopening");
        Assert(store.Count(result: "合格") == 2, "snapshotted results are filterable");
        VerifyFileLimits(store, directory, cap);
        RunFullTorqueSnapshotRollCheck(Path.Combine(directory, "full-torque-snapshot"));
        RunFullTestOriginRollCheck(Path.Combine(directory, "full-test-origin"));
    }

    private static void RunJudgementContextChecks(string directory)
    {
        const long cap = 65_536;
        TestRecord Record(string name, bool? unit, double? angle, string result = "合格") => new()
        {
            ToolId = 5, ToolName = name, SerialNumber = "JUDGEMENT-CONTEXT",
            StartedAt = DateTimeOffset.UnixEpoch, EndedAt = DateTimeOffset.UnixEpoch,
            TestMode = "最大值", ResultValue = 10, Result = result,
            JudgementUsesKgfCentimetres = unit, MeasuredAngleDegrees = angle
        };
        var store = new HistoryShardStore(directory, cap);
        store.Initialize();
        var old = Record("legacy", null, null, "不合格");
        store.Add(old, Array.Empty<double>());
        var path = Directory.GetFiles(directory, "history-*.db").Single();
        using (var connection = TestOpen(path))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "ALTER TABLE history_records DROP COLUMN judgement_uses_kgf_centimetres; " +
                "ALTER TABLE history_records DROP COLUMN measured_angle_degrees";
            command.ExecuteNonQuery();
        }
        var legacy = store.Query().Single();
        Assert(legacy.JudgementUsesKgfCentimetres is null && legacy.MeasuredAngleDegrees is null &&
            legacy.Result == "不合格", "legacy missing columns project null without changing result");
        store = new HistoryShardStore(directory, cap);
        store.Initialize();
        var metric = Record("metric", true, 0);
        var standard = Record("standard", false, 45.25, "不合格");
        var unknown = Record("unknown", null, null);
        store.Add(metric, Array.Empty<double>());
        store.AddOnce(standard, Array.Empty<double>(), "judgement-context-receipt");
        unknown.Id = 500;
        store.Import(unknown, Array.Empty<double>());
        var replay = Record("replay", true, 99);
        Assert(store.AddOnce(replay, Array.Empty<double>(), "judgement-context-receipt") == standard.Id,
            "receipt replay keeps original judgement context");
        store = new HistoryShardStore(directory, cap);
        store.Initialize();
        var records = store.LoadHistory();
        Assert(records.Single(record => record.Id == old.Id).JudgementUsesKgfCentimetres is null &&
            records.Single(record => record.Id == old.Id).MeasuredAngleDegrees is null &&
            records.Single(record => record.Id == old.Id).Result == "不合格" &&
            records.Single(record => record.Id == metric.Id).JudgementUsesKgfCentimetres == true &&
            records.Single(record => record.Id == metric.Id).MeasuredAngleDegrees == 0 &&
            records.Single(record => record.Id == standard.Id).JudgementUsesKgfCentimetres == false &&
            records.Single(record => record.Id == standard.Id).MeasuredAngleDegrees == 45.25 &&
            records.Single(record => record.Id == standard.Id).Result == "不合格" &&
            records.Single(record => record.Id == unknown.Id).JudgementUsesKgfCentimetres is null &&
            records.Single(record => record.Id == unknown.Id).MeasuredAngleDegrees is null,
            "true false null and measured angle survive import, replay and reopen");

        var rollDirectory = Path.Combine(directory, "full-legacy");
        var rollStore = new HistoryShardStore(rollDirectory, cap);
        rollStore.Initialize();
        var fullOld = Record("full-legacy", null, null, "不合格");
        rollStore.Add(fullOld, Array.Empty<double>());
        var fullPath = Directory.GetFiles(rollDirectory, "history-*.db").Single();
        using (var connection = TestOpen(fullPath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA max_page_count=15; " +
                "ALTER TABLE history_records DROP COLUMN judgement_uses_kgf_centimetres; " +
                "ALTER TABLE history_records DROP COLUMN measured_angle_degrees";
            command.ExecuteNonQuery();
            FillHistoryTableForRollTest(connection, toolId: 5);
        }
        rollStore = new HistoryShardStore(rollDirectory, cap);
        rollStore.Initialize();
        var current = Record("full-new", true, 37.5);
        rollStore.Add(current, Array.Empty<double>());
        rollStore = new HistoryShardStore(rollDirectory, cap);
        rollStore.Initialize();
        var rolled = rollStore.Query();
        Assert(Directory.GetFiles(rollDirectory, "history-*.db").Length >= 2 && rolled.Count == 2 &&
            rolled.Single(record => record.Id == fullOld.Id).JudgementUsesKgfCentimetres is null &&
            rolled.Single(record => record.Id == fullOld.Id).MeasuredAngleDegrees is null &&
            rolled.Single(record => record.Id == fullOld.Id).Result == "不合格" &&
            rolled.Single(record => record.Id == current.Id).JudgementUsesKgfCentimetres == true &&
            rolled.Single(record => record.Id == current.Id).MeasuredAngleDegrees == 37.5,
            "full legacy shard and new shard retain distinct judgement contexts");
        AssertShardFileLimits(rollDirectory, cap, "judgement context roll");
    }

    private static void RunFullTorqueSnapshotRollCheck(string directory)
    {
        const long cap = 65_536;
        TestRecord Record(string name) => new()
        {
            ToolId = 3, ToolName = name, SerialNumber = "TORQUE-SNAPSHOT",
            StartedAt = DateTimeOffset.UnixEpoch, EndedAt = DateTimeOffset.UnixEpoch,
            TestMode = "最大值", ResultValue = 10, Result = "合格"
        };
        var store = new HistoryShardStore(directory, cap);
        store.Initialize();
        var old = Record("old-full-torque");
        store.Add(old, new[] { 10.0 });
        var path = Directory.GetFiles(directory, "history-*.db").Single();
        using (var connection = TestOpen(path))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA max_page_count=15; " +
                "ALTER TABLE history_records DROP COLUMN torque_target; " +
                "ALTER TABLE history_records DROP COLUMN torque_lower_limit; " +
                "ALTER TABLE history_records DROP COLUMN torque_upper_limit";
            command.ExecuteNonQuery();
            FillHistoryTableForRollTest(connection, toolId: 3);
        }
        store = new HistoryShardStore(directory, cap);
        store.Initialize();
        var legacy = store.Query().Single();
        Assert(legacy.TorqueTarget is null && legacy.TorqueLowerLimit is null &&
            legacy.TorqueUpperLimit is null, "full legacy shard keeps unknown torque snapshots");
        var current = Record("new-full-torque");
        current.TorqueTarget = 10;
        current.TorqueLowerLimit = 9;
        current.TorqueUpperLimit = 11;
        store.Add(current, new[] { 10.0 });
        store = new HistoryShardStore(directory, cap);
        store.Initialize();
        var restored = store.Query().Single(record => record.Id == current.Id);
        Assert(Directory.GetFiles(directory, "history-*.db").Length >= 2 && store.Count() == 2 &&
            restored.TorqueTarget == 10 && restored.TorqueLowerLimit == 9 &&
            restored.TorqueUpperLimit == 11,
            "full legacy shard rolls and preserves new torque snapshots");
        AssertShardFileLimits(directory, cap, "full torque snapshot roll");
    }

    private static void RunFullTestOriginRollCheck(string directory)
    {
        const long cap = 65_536;
        TestRecord Record(string name, string? origin = null) => new()
        {
            ToolId = 4, ToolName = name, SerialNumber = "TEST-ORIGIN",
            StartedAt = DateTimeOffset.UnixEpoch, EndedAt = DateTimeOffset.UnixEpoch,
            TestMode = "最大值", ResultValue = 10, Result = "合格", TestOrigin = origin
        };
        var store = new HistoryShardStore(directory, cap);
        store.Initialize();
        var old = Record("old-full-origin", TestRecord.ManualOrigin);
        store.Add(old, new[] { 10.0 });
        var path = Directory.GetFiles(directory, "history-*.db").Single();
        using (var connection = TestOpen(path))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA max_page_count=15; " +
                "ALTER TABLE history_records DROP COLUMN test_origin";
            command.ExecuteNonQuery();
            FillHistoryTableForRollTest(connection, toolId: 4);
        }
        store = new HistoryShardStore(directory, cap);
        store.Initialize();
        var legacy = store.Query().Single();
        Assert(legacy.TestOrigin is null && !legacy.IsAutomaticTest,
            "full legacy shard projects an unknown test origin");
        var current = Record("new-full-origin", TestRecord.AutomaticOrigin);
        store.Add(current, new[] { 10.0 });
        store = new HistoryShardStore(directory, cap);
        store.Initialize();
        var records = store.Query();
        var restored = records.Single(record => record.Id == current.Id);
        Assert(Directory.GetFiles(directory, "history-*.db").Length >= 2 && store.Count() == 2 &&
            records.Single(record => record.Id == old.Id).TestOrigin is null &&
            restored.TestOrigin == TestRecord.AutomaticOrigin && restored.IsAutomaticTest,
            "full legacy shard rolls and preserves new test origins");
        AssertShardFileLimits(directory, cap, "full test-origin roll");
    }

    private static void AssertShardFileLimits(string directory, long cap, string scenario)
    {
        foreach (var path in Directory.GetFiles(directory, "history-*.db"))
            Assert(new FileInfo(path).Length <= cap, $"{scenario} obeys hard file byte limits");
    }

    private static void FillHistoryTableForRollTest(SqliteConnection connection, long toolId)
    {
        // CREATE TABLE can hit max_page_count while history_records still has room
        // in an existing leaf page. Fill the actual owner table with smaller rows
        // on the same ID/tool/time keys as the following real record instead.
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO history_records
              (id, record_state, tool_id, tool_name, serial_number, started_at, ended_at,
               started_ticks, test_mode, channel, sample_period_us, sample_rate_hz,
               dropped_samples, result_value, sample_count, chunk_count, cm, cmk, result)
            VALUES
              ($id, 'X', $toolId, '', '', '', '', $ticks, '', 0, 0, 0, 0, 0, 0, 0,
               NULL, NULL, '测试')
            """;
        var id = command.Parameters.Add("$id", SqliteType.Integer);
        command.Parameters.AddWithValue("$toolId", toolId);
        command.Parameters.AddWithValue("$ticks", DateTimeOffset.UnixEpoch.UtcDateTime.Ticks);
        for (long value = 2; value < 100_000; value++)
        {
            id.Value = value;
            try { command.ExecuteNonQuery(); }
            catch (SqliteException exception) when (exception.SqliteErrorCode == 13) { return; }
        }
        throw new InvalidOperationException("History roll self-test could not fill its capped owner table.");
    }

    private static void SetTestState(string directory, long id, string state)
    {
        foreach (var path in Directory.GetFiles(directory, "history-*.db"))
        {
            using var connection = TestOpen(path);
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE history_records SET record_state=$state WHERE id=$id";
            command.Parameters.AddWithValue("$state", state);
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }
    }

    private static void SetDeleteFailureTrigger(string directory, long id, bool create)
    {
        foreach (var path in Directory.GetFiles(directory, "history-*.db"))
        {
            using var connection = TestOpen(path);
            using var command = connection.CreateCommand();
            if (create)
            {
                command.CommandText = "SELECT COUNT(*) FROM sample_chunks WHERE record_id=$id";
                command.Parameters.AddWithValue("$id", id);
                if (Convert.ToInt64(command.ExecuteScalar()) == 0) continue;
                command.Parameters.Clear();
            }
            command.CommandText = create
                ? $"""
                    CREATE TRIGGER selftest_fail_delete BEFORE DELETE ON sample_chunks
                    WHEN OLD.record_id={id}
                    BEGIN SELECT RAISE(ABORT,'simulated cleanup failure'); END;
                    """
                : "DROP TRIGGER IF EXISTS selftest_fail_delete";
            command.ExecuteNonQuery();
        }
    }

    private sealed class FailingSamples : IReadOnlyList<double>
    {
        public int Count => 5000;
        public double this[int index] => index < 2500 ? index : throw new IOException("Simulated waveform source failure.");
        public IEnumerator<double> GetEnumerator() => Enumerable.Range(0, Count).Select(index => this[index]).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static void AssertSamples(double[]? actual, double[] expected)
    {
        Assert(actual is not null && actual.Length == expected.Length, "waveform length");
        for (var i = 0; i < expected.Length; i++)
            Assert(BitConverter.DoubleToInt64Bits(actual![i]) == BitConverter.DoubleToInt64Bits(expected[i]),
                $"lossless waveform sample {i}");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("History storage self-test failed: " + message);
    }
}
