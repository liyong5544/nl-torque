using Nl.Torque.Models;
using Nl.Torque.Services;
using Nl.Torque.History;

public sealed class TorqueResultsWorkflow(ToolStore store, CurveStorageSettings? curveStorage = null)
{
    private readonly ResultHistoryReader reader = new(store);

    private IReadOnlyDictionary<long, MeasurementCurveRecord> PairedCurves(IReadOnlyList<TestRecord> records)
    {
        if (curveStorage is null) return new Dictionary<long, MeasurementCurveRecord>();
        return records.Select(record => record.Id).Chunk(500)
            .SelectMany(ids => new MeasurementCurveStore(curveStorage.DirectoryPath).QueryTorque(ids))
            .GroupBy(curve => curve.ReferenceId).ToDictionary(group => group.Key, group => group.Last());
    }
    public HistoryPage Query(HistoryFilter filter, int offset, int limit) => reader.Query(filter with { Category = "torque" }, offset, limit);
    public object QueryResponse(HistoryFilter filter, int offset, int limit, bool selectAll)
    {
        var page = Query(filter, selectAll ? 0 : offset, selectAll ? 1048575 : limit);
        if (selectAll) ResultHistoryReader.ValidateSelectionPage(page);
        var rows = reader.Rows(page.Records, (r, _) => $"CH{r.Channel}");
        return selectAll ? (object)new { total = page.Total, rows } : new { category = "torque", total = page.Total, rows };
    }
    public byte[] ExportFiltered(HistoryFilter filter)
    {
        var page = Query(filter, 0, 10000);
        if (page.Total > 10000) throw new ArgumentException("最多导出 10000 条记录，请调整筛选范围。");
        return Export(page.Records);
    }
    public byte[] ExportSelected(IReadOnlyList<long> ids) => Export(reader.Selected(ids, 1048575));
    internal byte[] Export(IReadOnlyList<TestRecord> records)
    {
        RequireTorque(records);
        return BusinessTableWriter.Write(TorqueResultTableWorkflow.Build(records, reader.Tools(), store.LoadSensors()));
    }
    public object Curve(long id)
    {
        var record = reader.Record(id); RequireTorque([record]);
        var samples = reader.Samples(id);
        var curve = PairedCurves([record]).GetValueOrDefault(id);
        if (curve is not null && (!curve.TorqueSamples.SequenceEqual(samples) || curve.AngleSamples.Length != samples.Length)) curve = null;
        return new { id, samples, angleSamples = curve?.AngleSamples, sampleRateHz = record.SampleRateHz };
    }
    public object Curves(IReadOnlyList<long> ids)
    {
        var records = reader.Selected(ids, 1000);
        RequireTorque(records);
        var rows = reader.Rows(records, (r, _) => $"CH{r.Channel}");
        var tools = reader.Tools();
        var statistics = records.GroupBy(r => (r.ToolId, r.TestMode)).Select(group =>
        {
            var first = group.First();
            var values = group.ToArray();
            var tool = tools.GetValueOrDefault(first.ToolId);
            var stats = tool is null || values.Length < 2 ? null : TorqueReportStatisticsWorkflow.Calculate(tool, values);
            return new { tool = first.ToolName, serial = first.SerialNumber, mode = first.TestMode,
                count = values.Length, mean = values.Average(r => Math.Abs(r.ResultValue)), cm = stats?.Cm, cmk = stats?.Cmk };
        }).ToArray();
        var paired = PairedCurves(records);
        var series = records.Select((record, i) =>
        {
            var samples = store.LoadTestSamples(record.Id) ?? [];
            var curve = paired.GetValueOrDefault(record.Id);
            if (curve is not null && (!curve.TorqueSamples.SequenceEqual(samples) || curve.AngleSamples.Length != samples.Length)) curve = null;
            return new { id = record.Id, row = rows[i], samples, angleSamples = curve?.AngleSamples, sampleRateHz = record.SampleRateHz };
        }).ToArray();
        // Selected records are ordered by test time and record ID.
        var latest = records[^1];
        var limits = records.All(r => r.ToolId == latest.ToolId) &&
            latest.ReportLowerLimit is double lower && latest.ReportUpperLimit is double upper
            ? new[] { new { lower, upper } }
            : [];
        return new { series, statistics, limits };
    }
    public object Statistics(IReadOnlyList<long> ids) => Statistics(reader.Selected(ids, 10000));
    internal object Statistics(IReadOnlyList<TestRecord> records)
    {
        RequireTorque(records); ResultHistoryReader.RequireOneTool(records);
        var tool = reader.Tools().GetValueOrDefault(records[0].ToolId) ?? throw new ArgumentException("工具档案不存在。");
        var s = TorqueReportStatisticsWorkflow.Calculate(tool, records);
        return new { category = "torque", count = records.Count, minimum = s.Minimum, maximum = s.Maximum, mean = s.Average,
            standardDeviation = s.StandardDeviation, cm = s.Cm, cmk = s.Cmk, passed = s.PassedCount };
    }
    internal static void RequireTorque(IReadOnlyList<TestRecord> records)
    {
        if (records.Any(r => r.IsPulseMeasurement)) throw new ArgumentException("请选择普通测试记录；脉冲单值不包含扭矩采样曲线。");
    }
}
