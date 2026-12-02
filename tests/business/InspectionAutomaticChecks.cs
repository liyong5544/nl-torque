using Nl.Torque.Models;
using Nl.Torque.Services;

internal static class InspectionAutomaticChecks
{
    internal static async Task Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "nl-inspection-auto-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            foreach (var mode in new[] { "最大值", "第一峰值" })
            {
                var dir = Path.Combine(root, mode);
                var store = new InspectionResultStore(dir);
                var sensor = new TorqueSensorProfile { Channel=1, CalibrationSlope=2, ZeroRawOffset=3, CalibrationOffset=1,
                    RatedOutput=2, CalibrationDate=BeijingClock.Today, CalibrationValidUntil=BeijingClock.Today.AddDays(30) };
                var tool = new ToolRecord { Id=1, Name="点检", SerialNumber="CHECK", InspectionEnabled=true, ProductionLine="A", Sensor="CH1",
                    Target=50, Threshold=10, LowerLimit=45, UpperLimit=55, FilterWindowSize=mode=="最大值"?5:1, TestMode=mode };
                TestSampleSnapshot snapshot = new() { State=1, TimestampNs=1_000_000, MainCycleUs=1000, Ft6AReadyMask=2 };
                using var run = new InspectionAutomaticTest(store, Path.Combine(dir,"spool"), () => snapshot, () => true);
                void Sample(double value) { snapshot.TimestampNs+=1_000_000; snapshot.Fx=999; snapshot.Fy=3+(value-1)/2; run.OnSample(snapshot); }
                async Task Measure(double peak, int attempts)
                {
                    for(var i=0;i<220;i++) Sample(0);
                    for(var i=0;i<20;i++) Sample(peak);
                    if(mode=="第一峰值") { for(var i=0;i<10;i++)Sample(peak*.8);for(var i=0;i<10;i++)Sample(peak*.9); }
                    for(var i=0;i<220;i++) Sample(0);
                    await Wait(()=>run.Status.Attempts==attempts && (!run.Status.Running||run.Status.Phase=="running"), "自动重启或完成");
                    // Saving and completion notifications are asynchronous.
                    await Task.Delay(20);
                }
                run.Start(tool,sensor);
                try { run.Start(tool,sensor); throw new Exception("重复启动未拒绝"); } catch(InvalidOperationException) { }
                await Measure(50,1); await Measure(70,2);
                if(run.Status.Successes!=1||store.LoadPassedForDate(BeijingClock.Today).Count!=0)throw new Exception("不合格计数或提前保存");
                await Measure(51,3); await Measure(49,4);
                await Wait(()=>run.Status.Passed&&!run.Status.Running,"完成状态");
                if (run.Status.Curves.Length != 3 || run.Status.Curves.Any(c => c.Samples.Length == 0 || c.Samples.Length > 1200 || c.Duration <= 0))
                    throw new Exception("点检应只保留三次合格曲线及有效时间轴");
                var all = run.Status.AttemptCurves;
                if (!all.Select(c => c.Attempt).SequenceEqual(new[] { 1, 2, 3, 4 }) ||
                    !all.Select(c => c.Result).SequenceEqual(new[] { "合格", "不合格", "合格", "合格" }) ||
                    !all.Select(c => c.Value).SequenceEqual(new[] { 50d, 70d, 51d, 49d }) ||
                    all.Any(c => c.Samples.Length == 0 || c.Samples.Length > 1200 || c.AngleSamples.Length != c.Samples.Length || c.SampleIndices.Length != c.Samples.Length))
                    throw new Exception("全部尝试曲线顺序、结果、值或采样对齐错误");
                var results = new InspectionResultsWorkflow(new ToolStore(dir, () => { }), dir, run.ReadStatus);
                using (var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(results.Result(tool.Id, run.Status.RunId, 2))))
                {
                    var rootElement = json.RootElement;
                    if (rootElement.GetProperty("curves").GetArrayLength() != 3 || rootElement.GetProperty("attemptCurves").GetArrayLength() != 2 ||
                        rootElement.GetProperty("attemptCurves")[0].GetProperty("attempt").GetInt32() != 3 || rootElement.GetProperty("runId").GetString() != run.Status.RunId)
                        throw new Exception("点检结果接口增量投影错误");
                }
                using (var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(results.Result(tool.Id, "old", 4))))
                    if (json.RootElement.GetProperty("attemptCurves").GetArrayLength() != 4) throw new Exception("运行标识变化未恢复全部曲线");
                var oldRunId = run.Status.RunId;
                var row=store.LoadPassedForDate(BeijingClock.Today).Single();
                if(!row.Measurements.SequenceEqual(new[]{50d,51d,49d})) throw new Exception("通道转换/滤波/峰值/合格保存");
                Sample(80); if(run.Status.Attempts!=4)throw new Exception("完成后仍计数");
                run.Start(tool,sensor);
                if (run.Status.AttemptCurves.Length != 0 || run.Status.Curves.Length != 0 || run.Status.RunId == oldRunId) throw new Exception("新点检未清空曲线或重置运行标识");
                snapshot.Ft6ADroppedSamples++;Sample(0);
                if(run.Status.Running||run.Status.Error is null)throw new Exception("丢样未中止");
                run.Start(tool,sensor);snapshot.State=0;Sample(0);
                if(run.Status.Running)throw new Exception("断开未中止");snapshot.State=1;
                run.Start(tool,sensor);run.Stop();Sample(50);if(run.Status.Running)throw new Exception("停止失败");
                sensor.CalibrationValidUntil=BeijingClock.Today.AddDays(-1);
                try {run.Start(tool,sensor);throw new Exception("过期标定未拒绝");}catch(ArgumentException){}
                Console.WriteLine($"PASS {mode}: CH1转换、滤波、自动循环、忽略不合格、三次保存、停止、断连、丢样、过期标定");
            }
            await CurveSaveRetries(root);
            await AttemptLimit(root);
            WorkflowDuplicateKeys(root);
            JudgementPersistence(root);
            LegacyInspectionHistory(root);
            await MissingAngleContinues(root);
            {
                var dir=Path.Combine(root,"save-failure");Directory.CreateDirectory(dir);
                var database=Path.Combine(dir,"inspection-results.db");Directory.CreateDirectory(database);
                TestSampleSnapshot snapshot=new(){State=1,Ft6AReadyMask=1,MainCycleUs=1000,TimestampNs=1_000_000};
                var tool=new ToolRecord{Id=2,InspectionEnabled=true,ProductionLine="B",Sensor="CH0",TestMode="最大值",Target=50,Threshold=10,LowerLimit=45,UpperLimit=55,FilterWindowSize=1};
                var sensor=new TorqueSensorProfile{Channel=0,RatedOutput=2,CalibrationDate=BeijingClock.Today,CalibrationValidUntil=BeijingClock.Today.AddDays(1)};
                using var run=new InspectionAutomaticTest(new InspectionResultStore(dir),Path.Combine(dir,"spool"),()=>snapshot,()=>true);
                run.Start(tool,sensor);
                void Sample(double v){snapshot.TimestampNs+=1_000_000;snapshot.Fx=v;run.OnSample(snapshot);}
                for(var n=1;n<=3;n++){
                    Sample(50);for(var i=0;i<220;i++)Sample(0);
                    if(n<3){await Wait(()=>run.Status.Attempts==n,"保存前累计");await Task.Delay(20);}
                }
                await Wait(()=>run.Status.Phase=="save-failed","保存失败状态");
                if(run.Status.Passed||run.Status.Successes!=2)throw new Exception("保存失败误报合格");
                Directory.Delete(database);run.RetrySave();
                try { await Wait(()=>run.Status.Passed&&!run.Status.Running,"重试保存完成"); } catch { throw new Exception(System.Text.Json.JsonSerializer.Serialize(run.Status)); }
                if(new InspectionResultStore(dir).LoadPassedForDate(BeijingClock.Today).Count!=1||run.Status.Attempts!=3)
                    throw new Exception("重试重复计数或重复保存");
                Console.WriteLine("PASS 保存失败不报合格、保留待存结果、重试仅提交一次");
            }
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(root,true); }
    }
    private static async Task CurveSaveRetries(string root)
    {
        foreach (var failedAttempt in new[] { 1, 2, 3, 4 })
        {
            var dir = Path.Combine(root, "curve-retry-" + failedAttempt);
            Directory.CreateDirectory(dir);
            var database = Path.Combine(dir, "measurement-curves.db");
            TestSampleSnapshot snapshot = new() { State=1, Ft6AReadyMask=1, MainCycleUs=1000, TimestampNs=1_000_000 };
            var tool = new ToolRecord { Id=10, InspectionEnabled=true, ProductionLine="C", Sensor="CH0", TestMode="最大值", Target=50, Threshold=10, LowerLimit=45, UpperLimit=55, FilterWindowSize=1 };
            var sensor = new TorqueSensorProfile { Channel=0, RatedOutput=2, CalibrationDate=BeijingClock.Today, CalibrationValidUntil=BeijingClock.Today.AddDays(1) };
            var store = new InspectionResultStore(dir);
            using var run = new InspectionAutomaticTest(store, Path.Combine(dir,"spool"), () => snapshot, () => true);
            run.Start(tool, sensor);
            void Sample(double v) { snapshot.TimestampNs += 1_000_000; snapshot.Fx=v; run.OnSample(snapshot); }
            for (var n=1; n<=4; n++)
            {
                if (n == failedAttempt)
                {
                    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                    if (File.Exists(database)) File.Move(database, database + ".backup");
                    Directory.CreateDirectory(database);
                }
                Sample(n == 2 ? 70 : 50);
                for (var i=0; i<220; i++) Sample(0);
                if (n == failedAttempt)
                {
                    await Wait(() => run.Status.Phase == "save-failed", "曲线保存失败状态");
                    if (run.Status.Attempts != n-1 || run.Status.AttemptCurves.Length != n-1 || run.Status.Successes != (n <= 2 ? n-1 : n-2) || run.Status.Curves.Length != run.Status.Successes)
                        throw new Exception("曲线保存失败时状态提前发布");
                    Directory.Delete(database);
                    if (File.Exists(database + ".backup")) File.Move(database + ".backup", database);
                    run.RetrySave();
                }
                var expectedSuccesses = n <= 2 ? 1 : n-1;
                await Wait(() => run.Status.Attempts == n && (n == 4 ? run.Status.Passed && !run.Status.Running : run.Status.Phase == "running"), "曲线保存重试完成");
                if (run.Status.Successes != expectedSuccesses || run.Status.Curves.Length != expectedSuccesses ||
                    run.Status.AttemptCurves.Length != n || !run.Status.AttemptCurves.Select(c => c.Attempt).SequenceEqual(Enumerable.Range(1, n)))
                    throw new Exception("曲线重试重复计数或预览");
                await Task.Delay(20);
            }
            var row = store.LoadPassedForDate(BeijingClock.Today).Single();
            if (!row.Measurements.SequenceEqual(new[] { 50d, 50d, 50d })) throw new Exception("曲线重试改变点检结果");
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={database}");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*), COUNT(DISTINCT recording_key) FROM angle_curves WHERE category='inspection'";
            using var reader = command.ExecuteReader();
            if (!reader.Read() || reader.GetInt32(0) != 4 || reader.GetInt32(1) != 4) throw new Exception("曲线重试记录数量错误");
            Console.WriteLine($"PASS 第 {failedAttempt} 次（{(failedAttempt == 2 ? "不合格" : "合格")}）曲线写失败重试");
        }
    }

    private static async Task AttemptLimit(string root)
    {
        foreach (var passAtLimit in new[] { false, true })
        {
            var dir = Path.Combine(root, "attempt-limit-" + passAtLimit);
            Directory.CreateDirectory(dir);
            var database = Path.Combine(dir, "measurement-curves.db");
            TestSampleSnapshot snapshot = new() { State=1, Ft6AReadyMask=1, MainCycleUs=1000, TimestampNs=1_000_000 };
            var tool = new ToolRecord { Id=21, InspectionEnabled=true, ProductionLine="D", Sensor="CH0", TestMode="最大值", Target=50, Threshold=10, LowerLimit=45, UpperLimit=55, FilterWindowSize=1 };
            var sensor = new TorqueSensorProfile { Channel=0, RatedOutput=2, CalibrationDate=BeijingClock.Today, CalibrationValidUntil=BeijingClock.Today.AddDays(1) };
            var store = new InspectionResultStore(dir);
            using var run = new InspectionAutomaticTest(store, Path.Combine(dir,"spool"), () => snapshot, () => true);
            run.Start(tool, sensor);
            void Sample(double value) { snapshot.TimestampNs += 1_000_000; snapshot.Fx=value; run.OnSample(snapshot); }
            void Measure(double value) { Sample(value); for (var i=0; i<220; i++) Sample(0); }
            for (var n=1; n<20; n++)
            {
                Measure(n is 1 or 19 ? 50 : 70);
                await Wait(() => run.Status.Attempts == n && run.Status.Phase == "running", "上限前应继续点检");
                await run.DrainAsync();
            }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Move(database, database + ".backup");
            Directory.CreateDirectory(database);
            Measure(passAtLimit ? 50 : 70);
            await Wait(() => run.Status.Phase == "save-failed", "第20次曲线保存失败");
            if (run.Status.Attempts != 19) throw new Exception("第20次保存失败时提前发布");
            Directory.Delete(database);
            File.Move(database + ".backup", database);
            run.RetrySave();
            await Wait(() => run.Status.Attempts == 20 && !run.Status.Running, "第20次重试后应停止");
            Measure(50);
            var status = run.Status;
            if (status.Passed != passAtLimit || status.Successes != (passAtLimit ? 3 : 2) ||
                !status.AttemptCurves.Select(c => c.Attempt).SequenceEqual(Enumerable.Range(1, 20)) ||
                status.Phase != (passAtLimit ? "completed" : "error") ||
                (passAtLimit ? status.Error is not null : status.Error?.Contains("20次点检尝试上限") != true))
                throw new Exception("点检上限终态错误或重试重复计数");
            if (store.LoadPassedForDate(BeijingClock.Today).Count() != (passAtLimit ? 1 : 0))
                throw new Exception("点检上限历史结果错误");
        }
    }

    private static void WorkflowDuplicateKeys(string root)
    {
        var tool = new ToolRecord { Id=20, InspectionEnabled=true, ProductionLine="D", LowerLimit=45, UpperLimit=55 };
        var workflow = new InspectionWorkflow(tool, new InspectionResultStore(Path.Combine(root,"keys")));
        TestRecord Record(string key, double value, string result) => new() { ToolId=tool.Id, RecordingKey=key, ResultValue=value, Result=result, EndedAt=DateTimeOffset.UnixEpoch };
        var first = Record("first", 50, "合格");
        var failed = Record("failed", 70, "不合格");
        var second = Record("second", 51, "合格");
        var third = Record("third", 49, "合格");
        foreach (var record in new[] { first, failed, second, third })
        {
            workflow.AcceptCompleted(record);
            var status = workflow.Status;
            workflow.AcceptCompleted(record);
            if (workflow.Status != status) throw new Exception("重复记录改变点检计数");
            var conflict = Record(record.RecordingKey, record.ResultValue + 1, record.Result);
            try { workflow.AcceptCompleted(conflict); throw new Exception("冲突记录未拒绝"); } catch (ArgumentException) { }
        }
        if (workflow.Status != (DailyInspectionState.Passed, 4, 3)) throw new Exception("重复记录后的点检状态错误");
        try { workflow.AcceptCompleted(Record("new",50,"合格")); throw new Exception("完成后新记录未拒绝"); } catch (InvalidOperationException) { }
        Console.WriteLine("PASS 合格及不合格重复标识、完成后重入和标识冲突");
    }

    private static async Task MissingAngleContinues(string root)
    {
        var dir = Path.Combine(root, "missing-angle-auto");
        var store = new InspectionResultStore(dir);
        TestSampleSnapshot snapshot = new() { State=1, Ft6AReadyMask=1, MainCycleUs=1000, TimestampNs=1_000_000 };
        var tool = new ToolRecord { Id=40, InspectionEnabled=true, ProductionLine="F", Sensor="CH0",
            TestMode="最大值", Target=50, Threshold=10, LowerLimit=45, UpperLimit=55, FilterWindowSize=1,
            AngleTargetDegrees=90, AngleTolerancePercent=10 };
        var sensor = new TorqueSensorProfile { Channel=0, RatedOutput=2, CalibrationDate=BeijingClock.Today,
            CalibrationValidUntil=BeijingClock.Today.AddDays(1) };
        using var run = new InspectionAutomaticTest(store, Path.Combine(dir, "spool"), () => snapshot, () => true);
        run.Start(tool, sensor);
        void Sample(double value) { snapshot.TimestampNs += 1_000_000; snapshot.Fx=value; run.OnSample(snapshot); }
        Sample(50); for (var i=0; i<220; i++) Sample(0);
        await Wait(() => run.Status.Attempts == 1 && run.Status.Phase == "running", "缺角度后继续自动点检");
        if (!run.Status.Running || run.Status.Passed || run.Status.Successes != 0 || run.Status.Result != "角度未判定" ||
            run.Status.AttemptCurves.Single().Result != "角度未判定" || store.LoadPassedForDate(BeijingClock.Today).Count != 0)
            throw new Exception("缺角度尝试不应合格、保存或停止");
        run.Stop();
    }

    private static void JudgementPersistence(string root)
    {
        var dir = Path.Combine(root, "judgement");
        var store = new InspectionResultStore(dir);
        var tool = new ToolRecord { Id=30, Name="容差点检", InspectionEnabled=true, ProductionLine="E", LowerLimit=45, UpperLimit=55 };
        var workflow = new InspectionWorkflow(tool, store);
        TestRecord Record(string key, double value, string result, bool? unit, double? angle = null) => new()
        {
            ToolId=tool.Id, RecordingKey=key, ResultValue=value, Result=result,
            JudgementUsesKgfCentimetres=unit, MeasuredAngleDegrees=angle, EndedAt=DateTimeOffset.UtcNow
        };
        var nm = Record("nm", 44.9995, "合格", false);
        workflow.AcceptCompleted(nm);
        var conflict = Record("nm", nm.ResultValue, "合格", true);
        conflict.EndedAt = nm.EndedAt;
        try { workflow.AcceptCompleted(conflict); throw new Exception("不同单位重复标识未拒绝"); } catch (ArgumentException) { }
        var mismatched = Record("mismatch", 50, "合格", false);
        mismatched.TorqueLowerLimit = 46;
        try { workflow.AcceptCompleted(mismatched); throw new Exception("点检参数不一致未拒绝"); } catch (ArgumentException) { }
        workflow.AcceptCompleted(Record("kg-fail", 44.9995, "不合格", true));
        workflow.AcceptCompleted(Record("kg", 44.99995, "合格", true));
        workflow.AcceptCompleted(Record("legacy-fail", 44.99995, "不合格", null));
        workflow.AcceptCompleted(Record("last", 55.0005, "合格", false));
        if (workflow.Status != (DailyInspectionState.Passed, 5, 3)) throw new Exception("逐次单位判定或计数错误");
        var row = store.LoadPassedForDate(BeijingClock.Today).Single();
        if (!row.Measurements.SequenceEqual(new[] { 45d, 45d, 55d }) ||
            row.MeasurementAngles is not null || !row.MeasurementKeys!.SequenceEqual(new[] { "nm", "kg", "last" }))
            throw new Exception("可信点检结果或角度/标识对齐错误");
        using (var today = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(store.ReadToday(tool.Id))))
            if (!today.RootElement.GetProperty("passed").GetBoolean() || today.RootElement.GetProperty("successes").GetInt32() != 3 ||
                today.RootElement.GetProperty("attempts").GetInt32() != 5) throw new Exception("点检读取重判结果");
        var previousUnit = TorqueUnits.UseKgfCentimetres;
        try
        {
            TorqueUnits.UseKgfCentimetres = !previousUnit;
            if (store.LoadPassedForDate(BeijingClock.Today).Single().Measurements.Length != 3)
                throw new Exception("切换单位改变历史点检");
        }
        finally { TorqueUnits.UseKgfCentimetres = previousUnit; }

        var angleTool = new ToolRecord { Id=31, InspectionEnabled=true, ProductionLine="E", LowerLimit=45, UpperLimit=55,
            AngleTargetDegrees=90, AngleTolerancePercent=10 };
        var forged = new[] { "forged1", "forged2", "forged3" }.Select(key => new TestRecord
        {
            ToolId=angleTool.Id, RecordingKey=key, ResultValue=50, Result="合格",
            JudgementUsesKgfCentimetres=false
        }).ToArray();
        try { store.SaveCompletedJudged(angleTool, forged, DateTimeOffset.UtcNow, 3); throw new Exception("缺角度的伪造合格未拒绝"); }
        catch (ArgumentException) { }
        var angleRun = new InspectionWorkflow(angleTool, store);
        TestRecord Angle(string key, string result, double? angle) => new()
        {
            ToolId=angleTool.Id, RecordingKey=key, ResultValue=50, Result=result, MeasuredAngleDegrees=angle,
            JudgementUsesKgfCentimetres=false, EndedAt=DateTimeOffset.UtcNow
        };
        angleRun.AcceptCompleted(Angle("missing", "角度未判定", null));
        if (angleRun.Status != (DailyInspectionState.InProgress, 1, 0)) throw new Exception("缺角度不应计合格或停止点检");
        var oldAngle = Angle("old-angle", "不合格", 80.9995);
        oldAngle.JudgementUsesKgfCentimetres = null;
        angleRun.AcceptCompleted(oldAngle);
        angleRun.AcceptCompleted(Angle("angle1", "合格", 81));
        angleRun.AcceptCompleted(Angle("angle2", "合格", 90));
        angleRun.AcceptCompleted(Angle("angle3", "合格", 99));
        var angleRow = store.LoadPassedForDate(BeijingClock.Today).Single(item => item.Id == angleRun.LastSavedId);
        if (angleRow.MeasurementAngles is null || !angleRow.MeasurementAngles.SequenceEqual(new double?[] { 81, 90, 99 }))
            throw new Exception("角度数据未按测量保存");

        var legacyTool = new ToolRecord { Id=32, InspectionEnabled=true, ProductionLine="E", LowerLimit=45, UpperLimit=55 };
        var legacyId = store.SaveCompleted(legacyTool, [45, 55, 50], DateTimeOffset.UtcNow);
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(dir, "inspection-results.db")}"))
        {
            db.Open(); using var command = db.CreateCommand();
            command.CommandText = "UPDATE inspection_results SET measurements_json='[44.9995,45,55,50]' WHERE id=$id";
            command.Parameters.AddWithValue("$id", legacyId); command.ExecuteNonQuery();
        }
        var legacy = store.LoadPassedForDate(BeijingClock.Today).Single(item => item.Id == legacyId);
        if (!legacy.Measurements.SequenceEqual(new[] { 45d, 55d, 50d })) throw new Exception("旧点检记录未严格判定");
        using (var today = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(store.ReadToday(legacyTool.Id))))
            if (!today.RootElement.GetProperty("passed").GetBoolean() || today.RootElement.GetProperty("successes").GetInt32() != 3)
                throw new Exception("旧点检当日读取未严格判定");
        var statistics = TorqueReportStatisticsWorkflow.Calculate(tool, [
            new TestRecord { ResultValue=44.9995, Result="合格" },
            new TestRecord { ResultValue=50, Result="不合格" },
            new TestRecord { TestMode=ToolRecord.PulseToolType, ResultValue=50, PulseLowerLimit=45, PulseUpperLimit=55, Result="已记录" }
        ]);
        if (statistics.PassedCount != 2) throw new Exception("统计未使用保存结果或改变旧脉冲语义");
        Console.WriteLine("PASS 逐次单位、历史点检、缺角度和报告判定一致性");
    }

    private static void LegacyInspectionHistory(string root)
    {
        var dir = Path.Combine(root, "legacy-history");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "inspection-results.db");
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
        {
            db.Open(); using var command = db.CreateCommand();
            command.CommandText = """
                CREATE TABLE inspection_results (id INTEGER PRIMARY KEY, tool_id INTEGER NOT NULL,
                    tool_name TEXT NOT NULL, serial_number TEXT NOT NULL, tool_type TEXT NOT NULL,
                    sensor TEXT NOT NULL, production_line TEXT NOT NULL, inspected_at TEXT NOT NULL,
                    target REAL NOT NULL, lower_limit REAL NOT NULL, upper_limit REAL NOT NULL,
                    result TEXT NOT NULL, measurements_json TEXT NOT NULL, attempt_count INTEGER,
                    measurement_angles_json TEXT, measurement_keys_json TEXT);
                INSERT INTO inspection_results VALUES
                    (1,101,'three','s','t','sensor','line',$time,50,45,55,'OK','[44.9995,50,55.0005]',5,'[1,null,3]','["a","b","c"]'),
                    (2,102,'mixed','s','t','sensor','line',$time,50,45,55,'OK','[44.9995,45,56,55,50]',5,'[1,2,3,4,5]','["a","b","c","d","e"]'),
                    (3,103,'nok','s','t','sensor','line',$time,50,45,55,'NOK','[45,50,55]',3,NULL,NULL),
                    (4,104,'mixed-incomplete','s','t','sensor','line',$time,50,45,55,'OK','[44.9995,45,56,55]',4,NULL,NULL);
                """;
            command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
            command.ExecuteNonQuery();
        }
        var store = new InspectionResultStore(dir);
        var rows = store.LoadPassedForDate(BeijingClock.Today);
        var three = rows.Single(row => row.Id == 1);
        if (!three.Measurements.SequenceEqual(new[] { 44.9995, 50d, 55.0005 }) ||
            three.MeasurementAngles is null || !three.MeasurementAngles.SequenceEqual(new double?[] { 1, null, 3 }) ||
            three.MeasurementKeys is null || !three.MeasurementKeys.SequenceEqual(new[] { "a", "b", "c" }))
            throw new Exception("旧三次合格记录未保持原值及角度标识");
        var mixed = rows.Single(row => row.Id == 2);
        if (!mixed.Measurements.SequenceEqual(new[] { 45d, 55d, 50d }) ||
            mixed.MeasurementAngles is null || !mixed.MeasurementAngles.SequenceEqual(new double?[] { 2, 4, 5 }) ||
            mixed.MeasurementKeys is null || !mixed.MeasurementKeys.SequenceEqual(new[] { "b", "d", "e" }) ||
            rows.Any(row => row.Id is 3 or 4))
            throw new Exception("旧混合尝试未严格筛选");
        foreach (var (id, passed, successes, attempts) in new[] { (101L, true, 3, 5), (102L, true, 3, 5),
            (103L, false, 3, 3), (104L, false, 2, 4) })
        {
            using var today = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(store.ReadToday(id)));
            if (today.RootElement.GetProperty("passed").GetBoolean() != passed ||
                today.RootElement.GetProperty("successes").GetInt32() != successes ||
                today.RootElement.GetProperty("attempts").GetInt32() != attempts)
                throw new Exception("旧点检当日读取判定不一致");
        }
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
        {
            db.Open(); using var command = db.CreateCommand();
            command.CommandText = "SELECT measurements_json FROM inspection_results WHERE id=1";
            if ((string?)command.ExecuteScalar() != "[44.9995,50,55.0005]") throw new Exception("读取改变了旧点检数据");
        }
        Console.WriteLine("PASS 旧三次合格及混合尝试历史兼容");
    }

    private static async Task Wait(Func<bool> ready,string message)
    {
        var until=DateTime.UtcNow.AddSeconds(5);while(!ready()){if(DateTime.UtcNow>until)throw new Exception(message);await Task.Delay(10);}
    }
}
