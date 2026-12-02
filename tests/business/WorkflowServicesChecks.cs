using System.Text.Json;
using ClosedXML.Excel;
using Nl.Torque.Models;
using Nl.Torque.Services;
using Nl.Torque.History;

internal static class WorkflowServicesChecks
{
    internal static void Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "nl-workflow-check-" + Guid.NewGuid().ToString("N"));
        var previousWebRoot = Environment.GetEnvironmentVariable("NL_V3_WEB_ROOT");
        try
        {
            var path = Path.Combine(root, "data");
            var denied = new ToolConfigurationWorkflow(Path.Combine(root, "denied"));
            Throws<UnauthorizedAccessException>(() => denied.Save(new(), () => throw new UnauthorizedAccessException()));
            Check(!Directory.Exists(Path.Combine(root, "denied")), "业务入口先检查权限，不初始化未授权存储");
            int refreshed = 0;
            bool capturing = false;
            var sensors = new SensorConfigurationWorkflow(path, _ => capturing, () => refreshed++);
            sensors.SaveDraft(new() { Channel = 0, Range = 200, Sensitivity = 2, Filter = 1, Identifier = "S0" }, () => { });
            var store = new ToolStore(path, () => { }); store.Initialize();
            Check(store.LoadSensors().Single().RequiresHardwareCalibration && refreshed == 1, "保存传感器草稿不冒充硬件确认，并刷新相关业务");
            capturing = true;
            Throws<InvalidOperationException>(() => sensors.Delete(0, () => { }));
            Throws<InvalidOperationException>(() => sensors.SaveDraft(new() { Channel = 0, Range = 200 }, () => { }));
            capturing = false;
            var preview = ToolConfigurationWorkflow.Preview(new() { Target = 100, Tolerance = 3, Unit = "kgf·cm" });
            Check(Math.Abs(preview.Lower - 97 * TorqueUnits.NewtonMetresPerKgfCentimetre) < 1e-12, "限值预览在业务层按输入单位换算，且不写入配置");
            Throws<ArgumentException>(() => ToolConfigurationWorkflow.Preview(new() { Target = 100, Tolerance = 100 }));
            Throws<ArgumentException>(() => ToolConfigurationWorkflow.Preview(new() { Target = 100, Tolerance = 3, Unit = "invalid" }));
            CalibrationWorkflow.ValidatePoint(new() { Standard = 100, Unit = "kgf·cm" }, 10, true);
            Throws<ArgumentException>(() => CalibrationWorkflow.ValidatePoint(new() { Standard = 101 }, 100, true));
            Throws<ArgumentException>(() => CalibrationWorkflow.ValidatePoint(new() { Standard = 1 }, 100, false));
            Throws<ArgumentException>(() => CalibrationWorkflow.ValidatePoint(new() { Standard = 0 }, 100, true));
            var tools = new ToolManagementWorkflow(path);
            var tool = tools.Save(new() { Name = "Product", Serial = "PROD-1", Type = "数显扳手", Channel = 0,
                Mode = "最大值", Target = 100, ThresholdPercent = 20, Tolerance = 3, CalibrationDays = 180, Filter = 1, ProductionLine = "A线" }, () => { });
            Check(tool.Threshold == 20 && tool.LowerLimit == 97 && tool.UpperLimit == 103, "工具业务保存计算门槛及上下限");
            var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var unitInput = JsonSerializer.Deserialize<ToolWrite>("""
                {"name":"Product","serial":"PROD-1","type":"数显扳手","channel":"0","mode":"最大值","target":"100","unit":"kgf·cm",
                 "thresholdPercent":"20","tolerance":"3","calibrationDays":"180","filter":"1","productionLine":"A线"}
                """, jsonOptions)!;
            unitInput.Id = tool.Id;
            var converted = tools.Save(unitInput, () => { });
            Check(Math.Abs(converted.Target - 100 * TorqueUnits.NewtonMetresPerKgfCentimetre) < 1e-12, "网页字符串参数由后端解析，保存时只换算一次单位");
            unitInput.Unit = "N·m"; tools.Save(unitInput, () => { });
            Check(store.LoadTools().Single(t => t.Id == tool.Id).ProductionLine == "A线", "普通产品工具保存时保留产线，不要求参与点检");
            foreach (var value in new[] { 98d, 102d })
                store.AddTestRecord(new TestRecord { ToolId = tool.Id, ToolName = tool.Name, SerialNumber = tool.SerialNumber,
                    TestOrigin = TestRecord.AutomaticOrigin, TestMode = "最大值", StartedAt = BeijingClock.Now, EndedAt = BeijingClock.Now,
                    Channel = 0, SampleCount = 3, SampleRateHz = 1000, ResultValue = value, TorqueTarget = 100,
                    TorqueLowerLimit = 97, TorqueUpperLimit = 103, Result = "合格" }, [0, value, 0]);
            var ids = store.QueryHistory(category: "torque").Select(x => x.Id).ToArray();
            var curveDirectory = Path.Combine(root, "configured-curves");
            var settings = new CurveStorageSettings(path);
            settings.Save(curveDirectory, product: Path.Combine(root, "product"), inspection: Path.Combine(root, "inspection-export"));
            var history = new HistoryService(store, settings);
            using (var data = JsonDocument.Parse(JsonSerializer.Serialize(history.Curve(ids[0]))))
                Check(data.RootElement.GetProperty("id").GetInt64() == ids[0] && data.RootElement.GetProperty("samples").GetArrayLength() == 3 &&
                    data.RootElement.GetProperty("angleSamples").ValueKind == JsonValueKind.Null && !File.Exists(Path.Combine(curveDirectory, "measurement-curves.db")), "旧工具曲线回退且查询不创建曲线库");
            var toolCurves = new MeasurementCurveStore(curveDirectory);
            toolCurves.SaveTorque(ids[0], "torque-key", [1, 2, 3], [0, null, 20], 500, DateTimeOffset.UtcNow);
            using (var data = JsonDocument.Parse(JsonSerializer.Serialize(history.Curve(ids[0]))))
                Check(data.RootElement.GetProperty("samples")[0].GetDouble() == 0 && data.RootElement.GetProperty("angleSamples").ValueKind == JsonValueKind.Null,
                    "历史 ID 复用时扭矩不一致不得关联角度");
            using (var data = JsonDocument.Parse(JsonSerializer.Serialize(history.Curves(ids))))
                Check(data.RootElement.GetProperty("series").EnumerateArray().Single(x => x.GetProperty("id").GetInt64() == ids[0]).GetProperty("angleSamples").ValueKind == JsonValueKind.Null,
                    "批量查询同样拒绝不匹配角度");
            var originalSamples = store.LoadTestSamples(ids[0])!;
            toolCurves.SaveTorque(ids[0], "torque-key", originalSamples, [0, null, 20], 1000, DateTimeOffset.UtcNow);
            using (var data = JsonDocument.Parse(JsonSerializer.Serialize(history.Curve(ids[0]))))
                Check(data.RootElement.GetProperty("samples")[1].GetDouble() == originalSamples[1] && data.RootElement.GetProperty("angleSamples")[0].GetDouble() == 0 &&
                    data.RootElement.GetProperty("angleSamples")[1].ValueKind == JsonValueKind.Null && data.RootElement.GetProperty("sampleRateHz").GetDouble() == 1000, "配置目录中的扭矩角度及采样率配对回读");
            using (var data = JsonDocument.Parse(JsonSerializer.Serialize(history.Curves(ids))))
                Check(data.RootElement.GetProperty("series").EnumerateArray().Single(x => x.GetProperty("id").GetInt64() == ids[0]).GetProperty("angleSamples")[2].GetDouble() == 20 &&
                    data.RootElement.GetProperty("series").EnumerateArray().Single(x => x.GetProperty("id").GetInt64() == ids[1]).GetProperty("angleSamples").ValueKind == JsonValueKind.Null, "批量曲线兼容新旧记录");
            using (var data = JsonDocument.Parse(JsonSerializer.Serialize(history.Statistics(ids))))
                Check(Math.Abs(data.RootElement.GetProperty("mean").GetDouble() - 100) < 1e-10 &&
                    Math.Abs(data.RootElement.GetProperty("standardDeviation").GetDouble() - Math.Sqrt(8)) < 1e-10, "统计使用所选测试结果和样本标准差");
            using (var data = JsonDocument.Parse(JsonSerializer.Serialize(history.Curves(ids))))
                Check(data.RootElement.GetProperty("series").GetArrayLength() == 2 &&
                    data.RootElement.GetProperty("series")[0].GetProperty("row").GetProperty("serial").GetString() == "PROD-1", "曲线和图例资料均由业务按记录编号读取");
            Throws<ArgumentException>(() => history.Curves([]));
            Throws<ArgumentException>(() => history.Curves(Enumerable.Range(1, 21).Select(x => (long)x).ToArray()));
            var torqueReport = new TorqueReportWorkflow(store, null!, null!).Preview(new() { Category = "torque", Ids = ids });
            Check(torqueReport.Fields.Single(x => x.Label == "工具名称 / Tool Name").Value == "Product" &&
                torqueReport.Fields.Single(x => x.Label == "样本数量 / Test Number").Value == "2" && torqueReport.Rows.Length == 2 &&
                torqueReport.Fields.Single(x => x.Label == "Cm / Cmk").Value == "0.35 / 0.35",
                "扭矩报告使用数据库记录组装字段、样本和传感器资料");
            var blank = new TorqueReportWorkflow(null!, null!, null!).Preview(new() { Category = "torque", TemplateOnly = true });
            Check(blank.Rows.Length == 0 && blank.Fields.Length == 18, "空白模板不读取数据库且保留18个字段");
            Throws<ArgumentException>(() => new TorqueReportWorkflow(store, null!, null!).Preview(new() { Category = "torque", TemplateOnly = true, Ids = ids }));
            using (var book = new XLWorkbook(new MemoryStream(history.ExportSelected(ids))))
            {
                var sheet = book.Worksheet("普通测试");
                Check(Enumerable.Range(1, 12).Select(i => sheet.Cell(1, i).GetString()).SequenceEqual(TorqueResultTableWorkflow.Headers) &&
                    sheet.Cell(2, 4).GetString() == "A线", "产品导出包含规定的12列及产线");
            }
            Throws<InvalidOperationException>(() => new StorageSettingsWorkflow(null!, () => true, () => throw new Exception("unexpected archive request"))
                .Save(new() { Directory = Path.Combine(root, "blocked") }, () => { }));
            Check(!Directory.Exists(Path.Combine(root, "blocked")), "测试占用时拒绝修改保存目录");
            var inspectionTool = new InspectionToolWorkflow(path).Save(new ToolWrite { Name = "Inspection", Serial = "INSPECT-1", Type = "数显扳手", Channel = 0,
                InspectionEnabled = true, ProductionLine = "A线", Mode = "最大值", Target = 100, ThresholdPercent = 20, Tolerance = 3, CalibrationDays = 180, Filter = 1 }, () => { });
            var archived = new TestRecord { ToolId = tool.Id, ToolName = "Archived pulse", SerialNumber = tool.SerialNumber,
                TestOrigin = TestRecord.PulseOrigin, TestMode = ToolRecord.PulseToolType, StartedAt = BeijingClock.Now,
                EndedAt = BeijingClock.Now, SampleCount = 1, ResultValue = 22, PulseLowerLimit = 20, PulseUpperLimit = 24 };
            store.AddTestRecord(archived, [22]);
            Check(history.Query(new(), 0, 20).Records.All(r => !r.IsPulseMeasurement), "普通历史隔离旧脉冲记录");
            Throws<ArgumentException>(() => history.ExportSelected([archived.Id]));
            Throws<ArgumentException>(() => history.Delete([archived.Id], () => { }));
            Check(store.QueryHistory(recordIds: [archived.Id]).Count == 1, "旧脉冲记录仍保存在数据库");
            var inspectionStore = new InspectionResultStore(path);
            var legacyInspectionId = inspectionStore.SaveCompleted(inspectionTool, [98, 100, 102], new DateTimeOffset(BeijingClock.Today.AddHours(8), BeijingClock.Offset));
            var results = new InspectionResultsWorkflow(store, path, (_, _, _) => null!);
            using (var data = JsonDocument.Parse(JsonSerializer.Serialize(results.Curves(legacyInspectionId))))
                Check(data.RootElement.GetProperty("curves").GetArrayLength() == 3 && data.RootElement.GetProperty("curves")[0].GetProperty("samples").ValueKind == JsonValueKind.Null &&
                    !File.Exists(Path.Combine(path, "measurement-curves.db")), "旧点检无 key 返回空槽且不创建曲线库");
            var keyedInspectionId = inspectionStore.SaveCompleted(inspectionTool, [98, 100, 102], new DateTimeOffset(BeijingClock.Today.AddHours(8), BeijingClock.Offset),
                measurementKeys: ["first", "missing", "third"]);
            var inspectionCurves = new MeasurementCurveStore(path);
            inspectionCurves.SaveInspection(0, "third", [3, 4], [null, 0], 300, DateTimeOffset.UtcNow);
            inspectionCurves.SaveInspection(9999, "first", [1, 2], [10, 20], 200, DateTimeOffset.UtcNow);
            inspectionCurves.SaveInspection(keyedInspectionId, "unrelated", [99], [99], 1, DateTimeOffset.UtcNow);
            using (var data = JsonDocument.Parse(JsonSerializer.Serialize(results.Curves(keyedInspectionId))))
            {
                var curves = data.RootElement.GetProperty("curves");
                Check(curves[0].GetProperty("index").GetInt32() == 1 && curves[0].GetProperty("recordingKey").GetString() == "first" && curves[0].GetProperty("samples")[0].GetDouble() == 1 &&
                    curves[1].GetProperty("recordingKey").GetString() == "missing" && curves[1].GetProperty("samples").ValueKind == JsonValueKind.Null &&
                    curves[2].GetProperty("angleSamples")[1].GetDouble() == 0, "按三次 key 顺序关联而非 referenceId，缺失位置保留");
            }
            using (var data = JsonDocument.Parse(JsonSerializer.Serialize(results.Query(null, null, "", "", "", 0, 20, false))))
                Check(data.RootElement.GetProperty("rows").EnumerateArray().Single(row => row.GetProperty("id").GetInt64() == keyedInspectionId)
                    .GetProperty("measurementKeys")[1].GetString() == "missing", "点检历史返回三次 key");
            Throws<ArgumentException>(() => results.Curves(long.MaxValue));
            var liveResults = new InspectionResultsWorkflow(store, path, (_, _, _) => new InspectionRunStatus(inspectionTool.Id, true, false, 1, 1, 98, "合格", "running", null, null)
            { Curves = [new InspectionQualifiedCurve(98, 1, [98, 99]) { AngleSamples = [0, null] }] });
            using (var data = JsonDocument.Parse(JsonSerializer.Serialize(liveResults.Result(inspectionTool.Id))))
                Check(data.RootElement.GetProperty("curves")[0].GetProperty("angleSamples")[0].GetDouble() == 0 &&
                    data.RootElement.GetProperty("curves")[0].GetProperty("angleSamples")[1].ValueKind == JsonValueKind.Null, "实时点检返回对齐角度");
            var emptyPath = Path.Combine(root, "missing-inspection");
            Check(new InspectionResultStore(emptyPath).QueryPassed().Count == 0 && !Directory.Exists(emptyPath), "查询缺失点检库不创建目录");
            var oldPath = Path.Combine(root, "legacy-inspection"); Directory.CreateDirectory(oldPath);
            var oldDb = Path.Combine(oldPath, "inspection-results.db");
            using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={oldDb}"))
            {
                connection.Open(); using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE inspection_results (id INTEGER PRIMARY KEY, tool_id INTEGER NOT NULL, tool_name TEXT NOT NULL, serial_number TEXT NOT NULL,
                        tool_type TEXT NOT NULL, sensor TEXT NOT NULL, production_line TEXT NOT NULL, inspected_at TEXT NOT NULL,
                        target REAL NOT NULL, lower_limit REAL NOT NULL, upper_limit REAL NOT NULL, result TEXT NOT NULL, measurements_json TEXT NOT NULL);
                    INSERT INTO inspection_results VALUES (1,1,'old','serial','type','sensor','line','2026-01-01T00:00:00+00:00',100,97,103,'OK','[98,100,102]');
                    """;
                command.ExecuteNonQuery();
            }
            var oldResults = new InspectionResultsWorkflow(store, oldPath, (_, _, _) => null!);
            using (var data = JsonDocument.Parse(JsonSerializer.Serialize(oldResults.Curves(1))))
                Check(data.RootElement.GetProperty("curves")[0].GetProperty("recordingKey").ValueKind == JsonValueKind.Null, "旧点检库缺列时回退空 key");
            using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={oldDb};Mode=ReadOnly"))
            {
                connection.Open(); using var command = connection.CreateCommand(); command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('inspection_results') WHERE name='measurement_keys_json'";
                Check(Convert.ToInt32(command.ExecuteScalar()) == 0, "查询旧点检库不迁移");
            }
            using (var book = new XLWorkbook(new MemoryStream(results.ExportDay(BeijingClock.Today))))
                Check(Enumerable.Range(1, 12).Select(i => book.Worksheet(1).Cell(1, i).GetString()).SequenceEqual(InspectionExcelService.Headers), "每日点检导出为规定的12列及三个测量值");
            using (var data = JsonDocument.Parse(JsonSerializer.Serialize(results.LineProgress(BeijingClock.Today))))
                Check(data.RootElement.GetProperty("completed").GetInt32() == 1, "产线完成数由 workflows 按当天结果计算");
            using (var book = new XLWorkbook(new MemoryStream(results.ExportLine(BeijingClock.Today))))
                Check(book.Worksheet(1).Cell(2, 10).GetString() == "合格", "产线点检表由数据库结果和工具档案组装");
            var dayFilter = new InspectionDayTableRequest { Date = BeijingClock.Today.ToString("yyyy-MM-dd"), Search = "INSPECT-1" };
            var dayTable = results.DayTable(dayFilter);
            Check(dayTable.Rows.Length == 1 && dayTable.Rows[0].Completed && dayTable.Rows[0].Cells.Length == 13 &&
                dayTable.Summary.Contains("实际点检数量：1"), "点检数据表的工具、日结果和筛选后统计均由业务组装");
            using (var book = new XLWorkbook(new MemoryStream(results.ExportTable(dayFilter))))
                Check(book.Worksheet(1).Cell(2, 3).GetString() == "INSPECT-1" && book.Worksheet(1).Cell(2, 10).GetString() == "合格", "点检表导出读取数据库，不接收网页单元格和统计文本");
            dayFilter.ColumnFilters[9] = ["未点检"];
            Check(results.DayTable(dayFilter).Rows.Length == 0, "点检列筛选规则在业务层执行");
            dayFilter.ColumnFilters.Clear();
            new InspectionResultStore(path).SaveCompleted(inspectionTool, [99, 100, 101], new DateTimeOffset(BeijingClock.Today.AddHours(9), BeijingClock.Offset));
            Check(results.DayTable(dayFilter).Rows.Single().Cells[6] == "99.0 N·m", "每日点检表在同日多次完成时选取最新记录");
            new InspectionToolWorkflow(path).Save(new() { Name = "Pending", Serial = "INSPECT-2", Type = "数显扳手", Channel = 0,
                InspectionEnabled = true, ProductionLine = "A线", Mode = "最大值", Target = 100, ThresholdPercent = 20, Tolerance = 3, CalibrationDays = 180, Filter = 1 }, () => { });
            dayFilter.Search = "";
            var withPending = results.DayTable(dayFilter);
            Check(withPending.Rows.Length == 2 && withPending.Summary.Contains("未点检数量：1"), "每日点检表保留尚未完成的应检工具并统计进度");
            var web = Path.Combine(root, "web"); Directory.CreateDirectory(web); File.WriteAllText(Path.Combine(web, "index.html"), "test");
            Environment.SetEnvironmentVariable("NL_V3_WEB_ROOT", web);
            int permissions = 0;
            Throws<UnauthorizedAccessException>(() => new ToolTypeConfigurationWorkflow(path).Apply(new() { Action = "image", OldName = "数显扳手",
                Image = Convert.ToBase64String(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) }, () => { if (++permissions > 1) throw new UnauthorizedAccessException(); }));
            Check(Directory.GetFiles(Path.Combine(ToolStore.StorageDirectory(path), "tool-images")).Length == 0, "图片关联保存失败时清理本次上传");
            var scanner = new ScannerWorkflow(null, path, "", true, "", "");
            using (var data = JsonDocument.Parse(JsonSerializer.Serialize(scanner.ResolveTool("prod-1", "test"))))
                Check(data.RootElement.GetProperty("id").GetInt64() == tool.Id, "扫码按序列号交给业务匹配工具");
            Throws<ArgumentException>(() => scanner.ResolveTool("prod-1", "inspection"));
            for (var i = 0; i < 100; i++)
            {
                var value = 98d + i % 2 * 4;
                store.AddTestRecord(new TestRecord { ToolId = tool.Id, ToolName = tool.Name, SerialNumber = tool.SerialNumber,
                    TestOrigin = TestRecord.AutomaticOrigin, TestMode = i < 98 ? "最大值" : "第一峰值", StartedAt = BeijingClock.Now,
                    EndedAt = BeijingClock.Now, Channel = 0, SampleCount = 3, SampleRateHz = 1000, ResultValue = value },
                    [0, value, 0]);
            }
            var batchIds = store.QueryHistory(limit: 100, category: "torque").Select(x => x.Id).ToArray();
            using (var data = JsonDocument.Parse(JsonSerializer.Serialize(history.Curves(batchIds))))
            {
                var groups = data.RootElement.GetProperty("statistics").EnumerateArray().ToArray();
                Check(data.RootElement.GetProperty("series").GetArrayLength() == 100 &&
                    groups.Length == 2 && groups.Sum(g => g.GetProperty("count").GetInt32()) == 100,
                    "一百条记录全部绘制并按测量模式统计");
            }
            var lineTool = store.LoadTools().Single(t => t.Id == tool.Id);
            lineTool.ProductionLine = "B线";
            store.SaveTool(lineTool);
            var reopened = new ToolStore(path, () => { });
            Check(reopened.LoadProductionLines().Contains("A线") && reopened.LoadProductionLines().Contains("B线"),
                "已用产线和新增产线均保存在工具数据库");
        }
        finally
        {
            Environment.SetEnvironmentVariable("NL_V3_WEB_ROOT", previousWebRoot);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
    private static void Check(bool value, string name) { if (!value) throw new Exception(name); Console.WriteLine("PASS " + name); }
    private static void Throws<T>(Action action) where T : Exception
    { try { action(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }
}
