using Nl.Torque.Models;
using Nl.Torque.Services;
using ClosedXML.Excel;

if (TorqueUnits.Significant(123.456) != 123 || TorqueUnits.Significant(0.00123456) != 0.00123 || TorqueUnits.Significant(-9.876) != -9.88 || TorqueUnits.Significant(0) != 0)
    throw new Exception("three significant digit normalization");

if (TestSessionService.ToolChannel(new ToolRecord { Sensor = "CH0" }) != 0 ||
    TestSessionService.ToolChannel(new ToolRecord { Sensor = "FT6A / CH0" }) != -1 ||
    TorqueUnits.AssociatedSensor("FT6A / CH0", []) != "--")
    throw new Exception("sensor channel format must reject the retired FT6A prefix");

if (args.Contains("--sensor-card-only")) { await SensorCardConfigurationChecks.Run(); return; }
if (args.Contains("--calibration-only")) { await CalibrationWorkflowChecks.Run(); return; }
if (args.Contains("--workflow-only")) { WorkflowServicesChecks.Run(); return; }
if (args.Contains("--torque-persistence-only")) { await TorquePersistenceChecks.Run(); return; }
if (args.Contains("--tool-parameters-only")) { await ToolParametersChecks.Run(); return; }
if (args.Contains("--session-only"))
{
    var check = typeof(TestSessionService).GetMethod("SelfTest", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
    if (check?.Invoke(null, null) is not true) throw new Exception("test session regression");
    Console.WriteLine("PASS test session regression"); await SessionPeakRulesChecks.Run(); await SessionAngleRecoveryChecks.Run(); return;
}
if (args.Contains("--inspection-only")) { await InspectionAutomaticChecks.Run(); return; }
if (args.Contains("--history-shards-only"))
{
    HistoryShardStoreSelfTest.Run();
    Console.WriteLine("PASS history shard regression"); return;
}

var dir = Path.Combine(Path.GetTempPath(), "nl-v3-storage-check-" + Guid.NewGuid().ToString("N"));
try
{
    var selfTest = typeof(TestSessionService).GetMethod("SelfTest", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
    if (selfTest is null || selfTest.Invoke(null, null) is not true) throw new Exception("v2 test session migration self-test");
    var store = new ToolStore(dir, () => { });
    store.Initialize();
    var sensor = new TorqueSensorProfile { Channel = 0, Name = "CH0-100 N·m", RangeMinimum = -100, RangeMaximum = 100, RatedOutput = 2 };
    store.SaveSensor(sensor);
    if (store.LoadSensors().Single(x => x.Channel == 0).RatedOutput != 2) throw new Exception("sensor roundtrip");
    var secondStore = new ToolStore(dir, () => { });
    secondStore.Initialize();
    sensor.RatedOutput = 3;
    secondStore.SaveSensor(sensor);
    if (store.LoadSensors().Single(x => x.Channel == 0).RatedOutput != 3) throw new Exception("sensor cross-instance refresh");
    var tool = store.SaveTool(new ToolRecord { Name = "测试工具", SerialNumber = "CHECK-001", Type = "数显扳手", Sensor = "CH0", Target = 50, Threshold = 10, LowerLimit = 45, UpperLimit = 55 });
    if (!store.LoadTools().Any(x => x.Id == tool.Id && x.Target == 50)) throw new Exception("tool roundtrip");
    if (tool.InspectionEnabled || tool.ProductionLine != "") throw new Exception("inspection defaults");
    tool.InspectionEnabled = true; tool.ProductionLine = "A 线"; store.SaveTool(tool);
    var inspected = new ToolStore(dir, () => { }); inspected.Initialize();
    var reloadedInspection = inspected.LoadTools().Single(x => x.Id == tool.Id);
    if (!reloadedInspection.InspectionEnabled || reloadedInspection.ProductionLine != "A 线") throw new Exception("inspection configuration roundtrip");
    if (DailyInspectionRule.Evaluate([], 45, 55) != DailyInspectionState.NotStarted || DailyInspectionRule.Evaluate([45, 56], 45, 55) != DailyInspectionState.InProgress || DailyInspectionRule.Evaluate([45, 56, 55, 50], 45, 55) != DailyInspectionState.Passed || DailyInspectionRule.Evaluate([45, 56, 55, 56, 56], 45, 55) != DailyInspectionState.InProgress) throw new Exception("daily inspection decision");
    if (DailyInspectionRule.Evaluate([56, 56, 56, 56, 56, 56, 45, 55], 45, 55) != DailyInspectionState.InProgress ||
        DailyInspectionRule.Evaluate([56, 56, 56, 56, 56, 56, 45, 55, 50], 45, 55) != DailyInspectionState.Passed)
        throw new Exception("inspection allows unlimited non-passing measurements");
    var workflow = new InspectionWorkflow(reloadedInspection, new InspectionResultStore(dir));
    foreach (var value in new[] { 45d, 56d, 55d, 50d })
        workflow.AcceptCompleted(new TestRecord { ToolId = tool.Id, ResultValue = value, Result = value >= 45 && value <= 55 ? "合格" : "不合格", EndedAt = DateTimeOffset.UtcNow });
    if (workflow.Status != (DailyInspectionState.Passed, 4, 3)) throw new Exception("inspection workflow");
    var inspectionStore = new InspectionResultStore(dir);
    var inspectionId = inspectionStore.SaveCompleted(reloadedInspection, [45, 56, 55, 50], DateTimeOffset.UtcNow);
    using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(dir, "inspection-results.db")}"))
    {
        db.Open(); using var command = db.CreateCommand();
        command.CommandText = "SELECT result, production_line, measurements_json FROM inspection_results WHERE id=$id";
        command.Parameters.AddWithValue("$id", inspectionId);
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.GetString(0) != "OK" || reader.GetString(1) != "A 线" || reader.GetString(2) != "[45,55,50]") throw new Exception("inspection result roundtrip");
    }
    try { inspectionStore.SaveCompleted(reloadedInspection, [45, 55], DateTimeOffset.UtcNow); throw new Exception("incomplete inspection accepted"); }
    catch (ArgumentException) { }
    var exportRows = inspectionStore.LoadPassedForDate(BeijingClock.Today);
    if (exportRows.Count != 2 || exportRows.Any(r => !r.Measurements.SequenceEqual(new[] { 45d, 55d, 50d }) || r.Mode != reloadedInspection.TestMode || r.CreatedAt != reloadedInspection.CreatedAt))
        throw new Exception("inspection export snapshots");
    using (var stream = new MemoryStream(InspectionExcelService.Export(exportRows, store.LoadSensors(), store.LoadTools().ToDictionary(t => t.Id))))
    using (var book = new XLWorkbook(stream))
    {
        var sheet = book.Worksheet(1);
        if (sheet.LastColumnUsed()!.ColumnNumber() != 17 ||
            Enumerable.Range(1, 17).Any(i => sheet.Cell(1, i).GetString() != InspectionExcelService.Headers[i - 1]) ||
            sheet.Cell(2, 9).GetDouble() != 45 || sheet.Cell(2, 10).GetDouble() != 55 || sheet.Cell(2, 11).GetDouble() != 50 || sheet.Cell(2, 12).GetString() != "合格")
            throw new Exception("inspection Excel columns and qualified values");
    }
    var type = store.LoadToolTypes().Single(x => x.Name == "数显扳手");
    store.SaveToolType(type.Name, new ToolTypeRecord { Name = "数显新名称", ImageFile = type.ImageFile, CreatedAt = type.CreatedAt });
    store.DeleteToolType("卡塔扳手");
    var reopened = new ToolStore(dir, () => { });
    reopened.Initialize();
    if (reopened.LoadToolTypes().Any(x => x.Name is "数显扳手" or "卡塔扳手") ||
        !reopened.LoadTools().Any(x => x.Id == tool.Id && x.Type == "数显新名称")) throw new Exception("tool type changes after reopen");
    var workbook = Path.Combine(dir, "check-export.xlsx");
    ToolExcelService.Export(workbook, reopened.LoadTools(), reopened);
    using (var excel = new XLWorkbook(workbook)) if (excel.Worksheet(1).Cell(1,1).GetString() != "序号") throw new Exception("tool export headers");
    var imported = ToolExcelService.Read(workbook, reopened, new ToolImportDefaults()).Single(x => x.SerialNumber == tool.SerialNumber);
    if (imported.Tool is not { } importedTool || imported.ExcelRow != 2 || importedTool.Target != tool.Target ||
        importedTool.ProductionLine != "A 线" || Math.Abs(importedTool.LowerLimit - tool.LowerLimit) > 1e-9 ||
        Math.Abs(importedTool.UpperLimit - tool.UpperLimit) > 1e-9)
        throw new Exception("tool Excel roundtrip: " + imported.Message);
    if (args.Contains("--tool-excel-only")) { Console.WriteLine("Tool Excel roundtrip passed"); return; }
    var record = new TestRecord { ToolId = tool.Id, ToolName = tool.Name, SerialNumber = tool.SerialNumber, StartedAt = DateTimeOffset.UtcNow, EndedAt = DateTimeOffset.UtcNow, TestMode = "最大值", ResultValue = 50 };
    store.AddTestRecord(record, new[] { 1d, 50d, 0d });
    var saved = store.QueryHistory(toolId: tool.Id).Single();
    if (!store.LoadTestSamples(saved.Id)!.SequenceEqual(new[] { 1d, 50d, 0d })) throw new Exception("history waveform roundtrip");
    if (store.QueryHistory(search: "HECK-00").Single().Id != saved.Id || store.QueryHistory(search: "测 工").Count != 0)
        throw new Exception("history substring search");
    store.SaveCalibration(sensor, [new CalibrationPoint { Sequence = 1, StandardTorque = 0, RawValue = 1, HasReading = true }]);
    try { store.DeleteSensor(0); throw new Exception("linked sensor deletion allowed"); }
    catch (InvalidOperationException error) when (error.Message.Contains("关联")) { }
    var changedTool = store.LoadTools().Single(x => x.Id == tool.Id);
    changedTool.Sensor = "CH1";
    store.SaveTool(changedTool);
    secondStore.DeleteSensor(0);
    if (store.LoadSensors().Any(x => x.Channel == 0) || store.LoadCalibrationPoints(0).Count != 0 ||
        store.QueryHistory(toolId: tool.Id).Count != 1) throw new Exception("sensor deletion roundtrip");
    store.DeleteTool(tool.Id);
    if (store.LoadTools().Any(x => x.Id == tool.Id) || store.QueryHistory(toolId: tool.Id).Count != 1 ||
        !store.LoadTestSamples(saved.Id)!.SequenceEqual(new[] { 1d, 50d, 0d })) throw new Exception("tool deletion preserves history");
    var denied = new ToolStore(dir, () => throw new UnauthorizedAccessException());
    try { denied.SaveSensor(sensor); throw new Exception("authorization did not reject"); }
    catch (UnauthorizedAccessException) { }
    try { denied.DeleteSensor(0); throw new Exception("deletion authorization did not reject"); }
    catch (UnauthorizedAccessException) { }
    Console.WriteLine("PASS: sensor, tool, history and authorization");
}
finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
