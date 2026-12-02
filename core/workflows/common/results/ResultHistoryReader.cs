using Nl.Torque.Models;
using Nl.Torque.Services;

namespace Nl.Torque.History;

public sealed record HistoryFilter(string Search = "", string Result = "", string Type = "", DateTimeOffset? From = null, DateTimeOffset? Before = null, string Category = "");
public sealed record HistoryPage(long Total, IReadOnlyList<TestRecord> Records);

// Shared persistence reads only. Each business owns category rules, statistics and export contents.
internal sealed class ResultHistoryReader(ToolStore store)
{
    private long[]? Resolve(HistoryFilter filter)
    {
        if (filter.Search.Length > 128 || filter.Type.Length > 128 || filter.Category is not ("" or "torque" or "inspection") ||
            filter.Result is not ("" or "合格" or "不合格" or "未设限"))
            throw new ArgumentException("筛选条件无效。");
        if (filter.From.HasValue && filter.Before.HasValue && filter.From >= filter.Before)
            throw new ArgumentException("日期范围无效。");
        return filter.Type.Length == 0 ? null : store.LoadTools()
            .Where(t => string.Equals(t.Type, filter.Type, StringComparison.OrdinalIgnoreCase))
            .Select(t => t.Id).ToArray();
    }

    public HistoryPage Query(HistoryFilter filter, int offset, int limit)
    {
        if (offset < 0 || offset > 1_000_000 || limit is < 1 or > 1048575)
            throw new ArgumentException("分页参数无效。");
        store.Initialize();
        var ids = Resolve(filter);
        if (filter.Category == "inspection") return new(0, []);
        var total = store.CountHistory(search: filter.Search, result: filter.Result, startedFrom: filter.From, startedBefore: filter.Before, toolIds: ids, category: "torque");
        var records = store.QueryHistory(search: filter.Search, offset: offset, limit: limit, result: filter.Result, startedFrom: filter.From, startedBefore: filter.Before, toolIds: ids, category: "torque");
        return new(total, records);
    }


    internal IReadOnlyDictionary<long, ToolRecord> Tools() { store.Initialize(); return store.LoadTools().ToDictionary(t => t.Id); }
    internal TestRecord Record(long id)
    {
        if (id <= 0) throw new ArgumentException("记录编号无效。");
        store.Initialize();
        return store.QueryHistory(limit: 1, recordIds: [id], category: "torque").SingleOrDefault() ?? throw new ArgumentException("记录不存在或已删除。");
    }
    internal double[] Samples(long id)
    {
        Record(id);
        return store.LoadTestSamples(id) ?? throw new ArgumentException("记录不存在或已删除。");
    }
    internal IReadOnlyList<TestRecord> Selected(IReadOnlyList<long> ids, int maximum)
    {
        if (ids.Count == 0) throw new ArgumentException("请先勾选记录。");
        if (ids.Count > maximum) throw new ArgumentException($"已勾选 {ids.Count} 条记录，此操作最多支持 {maximum} 条。请取消部分勾选后重试。");
        if (ids.Any(x => x <= 0) || ids.Distinct().Count() != ids.Count)
            throw new ArgumentException("所选记录的编号无效或重复，请刷新后重新勾选。");
        store.Initialize();
        var records = ids.Chunk(500).SelectMany(batch => store.QueryHistory(limit: batch.Length, recordIds: batch, category: "torque")).OrderBy(x => x.StartedAt).ThenBy(x => x.Id).ToArray();
        if (records.Length != ids.Count) throw new ArgumentException("部分记录已不存在，请刷新后重新选择。");
        return records;
    }
    internal static void RequireOneTool(IReadOnlyList<TestRecord> records)
    {
        if (records.Select(x => x.ToolId).Distinct().Count() != 1) throw new ArgumentException("请选择同一工具、同一测量类型的记录。");
        if (records.Any(x => !double.IsFinite(x.ResultValue))) throw new ArgumentException("记录包含无效测量值。");
    }
    internal object[] Rows(IReadOnlyList<TestRecord> records, Func<TestRecord, ToolRecord?, string?> sensor)
    {
        var tools = Tools();
        return records.Select(x => (object)new { id = x.Id, time = x.StartedAt, tool = x.ToolName, serial = x.SerialNumber,
            inspectionEnabled = tools.GetValueOrDefault(x.ToolId)?.InspectionEnabled,
            type = tools.GetValueOrDefault(x.ToolId)?.Type, line = tools.GetValueOrDefault(x.ToolId)?.ProductionLine,
            sensor = sensor(x, tools.GetValueOrDefault(x.ToolId)), mode = x.TestMode, value = x.ResultValue,
            target = x.ReportTargetValue, lower = x.ReportLowerLimit, upper = x.ReportUpperLimit,
            tolerancePercent = ToolRecord.GetTorqueTolerancePercent(x.ReportTargetValue, x.ReportLowerLimit, x.ReportUpperLimit),
            angle = new { targetDegrees = x.AngleTargetDegrees, tolerancePercent = x.AngleTolerancePercent },
            result = x.DisplayResult }).ToArray();
    }
    internal static void ValidateSelectionPage(HistoryPage page)
    {
        if (page.Total > 1048575) throw new ArgumentException("筛选结果超过 Excel 单表上限，请缩小范围。");
        if (page.Total != page.Records.Count) throw new InvalidOperationException("记录正在变化，请重新查询后全选。");
    }
}
