using Nl.Torque.Models;
using Nl.Torque.Services;

public sealed class InspectionResultsWorkflow(ToolStore store, string storePath, Func<string?, int, bool, InspectionRunStatus> liveStatus)
{
    public object Query(DateTimeOffset? from, DateTimeOffset? before, string search, string type, string line, int offset, int limit, bool selectAll)
    {
        if (offset < 0 || limit is < 1 or > 100 || (from.HasValue && before.HasValue && from >= before)) throw new ArgumentException("分页参数或日期范围无效。");
        var found = new InspectionResultStore(storePath).QueryPassed(from, before, search, type, line);
        if (selectAll && found.Count > 10000) throw new ArgumentException("筛选结果超过 10000 条，请缩小筛选范围后全选。 ");
        store.Initialize();
        var tools = store.LoadTools().ToDictionary(t => t.Id);
        var rows = found.Skip(selectAll ? 0 : offset).Take(selectAll ? 10000 : limit).Select(x => new { id = x.Id, time = x.InspectedAt?.ToOffset(BeijingClock.Offset).ToString("yyyy-MM-dd HH:mm:ss"), tool = x.ToolName, serial = x.SerialNumber, mode = x.Mode,
            value = string.Join(" / ", x.Measurements.Select(v => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture))),
            target = tools.GetValueOrDefault(x.ToolId)?.Target, upper = x.Upper, lower = x.Lower,
            tolerancePercent = tools.GetValueOrDefault(x.ToolId)?.TorqueTolerancePercent,
            angle = new { targetDegrees = tools.GetValueOrDefault(x.ToolId)?.AngleTargetDegrees, tolerancePercent = tools.GetValueOrDefault(x.ToolId)?.AngleTolerancePercent },
            inspectionEnabled = true, result = "合格", line = x.ProductionLine, type = x.ToolType, measurements = x.Measurements,
            measurementAngles = x.MeasurementAngles, measurementKeys = Keys(x), sensor = x.Sensor, createdAt = x.CreatedAt?.ToString("yyyy-MM-dd HH:mm:ss") });
        return new { category = "inspection", rows, total = found.Count, lines = new InspectionResultStore(storePath).ProductionLines(), lineProgress = selectAll && from.HasValue && before == from.Value.AddDays(1) ? LineProgress(from.Value.Date) : null };
    }
    private static string?[] Keys(InspectionExportRow row) => Enumerable.Range(0, 3)
        .Select(i => row.MeasurementKeys?.ElementAtOrDefault(i))
        .Select(key => string.IsNullOrWhiteSpace(key) ? null : key).ToArray();

    public object Curves(long id)
    {
        if (id <= 0) throw new ArgumentException("记录编号无效。");
        var row = new InspectionResultStore(storePath).QueryPassed(recordId: id).SingleOrDefault()
            ?? throw new ArgumentException("记录不存在或已删除。");
        var keys = Keys(row);
        var found = new MeasurementCurveStore(storePath).QueryInspection(keys.Where(key => key is not null).Select(key => key!).Distinct().ToArray())
            .ToDictionary(curve => curve.RecordingKey, StringComparer.Ordinal);
        var curves = keys.Select((key, i) =>
        {
            var curve = key is null ? null : found.GetValueOrDefault(key);
            return new { index = i + 1, recordingKey = key, samples = curve?.TorqueSamples,
                angleSamples = curve?.AngleSamples, sampleRateHz = (double?)curve?.SampleRateHz };
        }).ToArray();
        return new { id, curves };
    }

    public object Result(long toolId, string? runId = null, int afterAttempt = 0, bool includeAttempts = true)
    {
        if (toolId <= 0 || afterAttempt < 0) throw new ArgumentException("工具编号或曲线游标无效。");
        var live = liveStatus(runId, afterAttempt, includeAttempts);
        return live.ToolId == toolId ? (object)new { passed=live.Passed, attempts=live.Attempts, successes=live.Successes, running=live.Running, liveTorque=live.LiveTorque, value=live.Value,
            measuredAngleDegrees=live.MeasuredAngleDegrees, angleTargetDegrees=live.AngleTargetDegrees,
            angleTolerancePercent=live.AngleTolerancePercent, result=live.Result, phase=live.Phase, error=live.Error, measurementMessage=live.MeasurementMessage, curves=live.Curves.Select(c => new { value=c.Value, duration=c.Duration, samples=c.Samples, angleSamples=c.AngleSamples, sampleIndices=c.SampleIndices, originalCount=c.OriginalCount, historyId=c.HistoryId, measurementIndex=c.MeasurementIndex, measuredAngleDegrees=c.MeasuredAngleDegrees, result="合格" }),
            runId=live.RunId, attemptCurves=includeAttempts ? live.AttemptCurves.Select(c => new { attempt=c.Attempt, result=c.Result, value=c.Value, duration=c.Duration, samples=c.Samples, angleSamples=c.AngleSamples, sampleIndices=c.SampleIndices, originalCount=c.OriginalCount, historyId=c.HistoryId }) : [] } : new InspectionResultStore(storePath).ReadToday(toolId);
    }
    public byte[] ExportDay(DateTime date)
    {
        store.Initialize();
        return InspectionExcelService.Export(new InspectionResultStore(storePath).LoadPassedForDate(date), store.LoadSensors(), store.LoadTools().ToDictionary(t => t.Id));
    }
    public InspectionDayTable DayTable(InspectionDayTableRequest input) => new InspectionDayTableWorkflow(store, storePath).Query(input);
    public byte[] ExportTable(InspectionDayTableRequest input) => new InspectionDayTableWorkflow(store, storePath).Export(input);
    public object LineProgress(DateTime date)
    {
        store.Initialize();
        var passed = new InspectionResultStore(storePath).LoadPassedForDate(date).Select(x => x.ToolId).ToHashSet();
        var groups = store.LoadTools().Where(t => t.InspectionEnabled && !t.IsPulseTool)
            .GroupBy(t => string.IsNullOrWhiteSpace(t.ProductionLine) ? "未设置产线" : t.ProductionLine.Trim())
            .Select(g => { var completedToolIds = g.Where(t => passed.Contains(t.Id)).Select(t => t.Id).ToArray(); var done = completedToolIds.Length; return new { name = g.Key, toolIds = g.Select(t => t.Id).ToArray(), completedToolIds, total = g.Count(), done, percent = (int)Math.Floor(100d * done / g.Count() + .5) }; }).ToArray();
        return new { groups, total = groups.Length, completed = groups.Count(g => g.done == g.total), partial = groups.Count(g => g.done > 0 && g.done < g.total), notStarted = groups.Count(g => g.done == 0) };
    }
    public byte[] ExportLine(DateTime date)
    {
        store.Initialize();
        var tools = store.LoadTools().Where(t => t.InspectionEnabled && !t.IsPulseTool).ToArray();
        var results = new InspectionResultStore(storePath).LoadPassedForDate(date)
            .GroupBy(x => x.ToolId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.InspectedAt).ThenByDescending(x => x.Id).First());
        var completed = tools.Count(t => results.ContainsKey(t.Id));
        var sensors = store.LoadSensors();
        var rows = tools.Select((t, i) =>
        {
            var result = results.GetValueOrDefault(t.Id);
            return new object?[] { i + 1, t.ProductionLine, t.InspectionEnabled ? "是" : "否", t.Name, t.SerialNumber, t.Type, TorqueUnits.Display(t.Target), t.TorqueTolerancePercent,
                result is null ? null : TorqueUnits.Display(result.Measurements[0]), result is null ? null : TorqueUnits.Display(result.Measurements[1]),
                result is null ? null : TorqueUnits.Display(result.Measurements[2]), result is null ? "未点检" : "合格", result?.Mode ?? t.TestMode, t.AngleTargetDegrees, t.AngleTolerancePercent,
                TorqueUnits.AssociatedSensor(result?.Sensor ?? t.Sensor, sensors), result?.InspectedAt?.ToOffset(BeijingClock.Offset).DateTime };
        }).ToArray();
        return BusinessTableWriter.Write(new BusinessReportTable("产线点检", InspectionExcelService.Headers, rows,
            $"应点检工具总数：{tools.Length}　实际点检数量：{completed}　未点检数量：{tools.Length - completed}　点检日期：{date:yyyy-MM-dd}"));
    }
}
