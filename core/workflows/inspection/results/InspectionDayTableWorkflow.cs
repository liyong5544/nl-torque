using System.Globalization;
using Nl.Torque.Services;

public sealed class InspectionDayTableRequest
{
    public string Date { get; set; } = "";
    public string Search { get; set; } = "";
    public Dictionary<int, string[]> ColumnFilters { get; set; } = [];
}
public sealed record InspectionDayRow(long ToolId, string[] Cells, bool Completed);
public sealed record InspectionDayTable(InspectionDayRow[] Rows, string Summary);

public sealed class InspectionDayTableWorkflow(ToolStore store, string storePath)
{
    public InspectionDayTable Query(InspectionDayTableRequest input)
    {
        if (!DateTime.TryParseExact(input.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
            input.Search is null || input.Search.Length > 128 || input.ColumnFilters is null ||
            input.ColumnFilters.Any(x => x.Key is < 0 or > 16 || x.Value is null || x.Value.Length > 10000 || x.Value.Any(v => v is null || v.Length > 512)))
            throw new ArgumentException("点检日期或筛选条件无效。");
        store.Initialize();
        var sensors = store.LoadSensors();
        var results = new InspectionResultStore(storePath).LoadPassedForDate(date)
            .GroupBy(x => x.ToolId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.InspectedAt).ThenByDescending(x => x.Id).First());
        var rows = store.LoadTools().Where(t => t.InspectionEnabled && !t.IsPulseTool).Select((tool, i) =>
        {
            var result = results.GetValueOrDefault(tool.Id);
            string Measurement(int n) => result is not null && n < result.Measurements.Length ? TorqueUnits.Format(result.Measurements[n]) : "--";
            string[] cells = [(i + 1).ToString(CultureInfo.InvariantCulture), tool.ProductionLine, tool.InspectionEnabled ? "是" : "否", tool.Name, tool.SerialNumber, tool.Type,
                TorqueUnits.Format(tool.Target), (tool.TorqueTolerancePercent is double TorqueTolerancePercent ? TorqueUnits.FormatSignificant(TorqueTolerancePercent) : "--"), Measurement(0), Measurement(1), Measurement(2), result is null ? "未点检" : "合格",
                result?.Mode ?? tool.TestMode, (tool.AngleTargetDegrees is double AngleTargetDegrees ? TorqueUnits.FormatSignificant(AngleTargetDegrees) : "--"), (tool.AngleTolerancePercent is double AngleTolerancePercent ? TorqueUnits.FormatSignificant(AngleTolerancePercent) : "--"), TorqueUnits.AssociatedSensor(result?.Sensor ?? tool.Sensor, sensors),
                result?.InspectedAt is DateTimeOffset time ? ReportPresentation.Time(time) : "--"];
            return new InspectionDayRow(tool.Id, cells, result is not null);
        }).Where(row => (input.Search.Trim().Length == 0 || string.Join(" ", row.Cells).Contains(input.Search.Trim(), StringComparison.OrdinalIgnoreCase)) &&
            input.ColumnFilters.All(filter => filter.Value.Contains(row.Cells[filter.Key], StringComparer.Ordinal))).ToArray();
        var done = rows.Count(x => x.Completed);
        return new(rows, $"应点检工具总数：{rows.Length}　实际点检数量：{done}　未点检数量：{rows.Length - done}　点检日期：{input.Date}");
    }
    public byte[] Export(InspectionDayTableRequest input)
    {
        var table = Query(input);
        if (table.Rows.Length > 10000) throw new ArgumentException("最多导出 10000 个点检工具，请缩小筛选范围。");
        return BusinessTableWriter.Write(new BusinessReportTable("点检数据表", InspectionExcelService.Headers,
            table.Rows.Select(x => x.Cells.Cast<object?>().ToArray()).ToArray(), table.Summary));
    }
}
