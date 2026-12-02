using Nl.Torque.Models;
using Nl.Torque.Services;

namespace Nl.Torque.History;

public sealed class HistoryService(ToolStore store, CurveStorageSettings? curveStorage = null)
{
    private readonly ResultHistoryReader reader = new(store);
    private readonly TorqueResultsWorkflow torque = new(store, curveStorage);
    public HistoryPage Query(HistoryFilter filter, int offset, int limit) => filter.Category switch
    {
        "torque" => torque.Query(filter, offset, limit),
        _ => reader.Query(filter, offset, limit)
    };
    public object QueryResponse(HistoryFilter filter, int offset, int limit, bool selectAll)
    {
        if (filter.Category == "torque") return torque.QueryResponse(filter, offset, limit, selectAll);
        var page = Query(filter, selectAll ? 0 : offset, selectAll ? 1048575 : limit);
        if (selectAll) ResultHistoryReader.ValidateSelectionPage(page);
        var rows = reader.Rows(page.Records, (r, _) => $"CH{r.Channel}");
        return selectAll ? (object)new { total = page.Total, rows } : new { category = filter.Category, total = page.Total, rows };
    }
    public byte[] ExportFiltered(HistoryFilter filter)
    {
        if (filter.Category == "torque") return torque.ExportFiltered(filter);
        var page = Query(filter, 0, 10000);
        if (page.Total > 10000) throw new ArgumentException("最多导出 10000 条记录，请调整筛选范围。");
        return ExportMixed(page.Records);
    }
    public byte[] ExportSelected(IReadOnlyList<long> ids) => ExportMixed(reader.Selected(ids, 1048575));
    private byte[] ExportMixed(IReadOnlyList<TestRecord> records) => torque.Export(records);
    public byte[] ExportTemplate(string category) => category == "torque"
        ? torque.Export([]) : throw new ArgumentException("报告类型无效。");
    public double[] Samples(long id) => reader.Samples(id);
    public object Curve(long id) => torque.Curve(id);
    public object Curves(IReadOnlyList<long> ids) => torque.Curves(ids);
    public object Statistics(IReadOnlyList<long> ids)
    {
        var records = reader.Selected(ids, 10000);
        return torque.Statistics(records);
    }
    public int Delete(IReadOnlyList<long> ids, Action authorize)
    {
        authorize();
        if (ids.Count is < 1 or > 10000 || ids.Any(x => x <= 0) || ids.Distinct().Count() != ids.Count) throw new ArgumentException("请选择 1 至 10000 条有效记录。");
        reader.Selected(ids, 10000);
        return store.DeleteTestRecords(ids);
    }

}
