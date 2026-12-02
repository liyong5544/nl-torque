using Nl.Torque.Models;
using Nl.Torque.Services;

public sealed class ToolImportWorkflow(string storePath)
{
    public List<ToolImportRow> Preview(ImportRequest request, Action authorize)
    {
        authorize();
        var importStore = new ToolStore(storePath, authorize);
        importStore.Initialize();
        var rows = ToolExcelBridge.Read(request.Content, importStore);
        return rows;
    }
    public int Commit(ImportRequest request, Action authorize)
    {
        authorize();
        var importStore = new ToolStore(storePath, authorize);
        importStore.Initialize();
        var rows = ToolExcelBridge.Read(request.Content, importStore);
        if (request.Selected is null || request.Selected.Count == 0 || request.Selected.Count > 10000 || request.Selected.Select(x => x.Row).Distinct().Count() != request.Selected.Count)
            throw new ArgumentException("请选择有效的导入行。 ");
        var selected = request.Selected.Select(x => {
            var row = rows.SingleOrDefault(r => r.ExcelRow == x.Row);
            if (row is null || !row.IsValid || row.Tool is null || row.Tool.IsPulseTool || row.Action != x.Action) throw new InvalidOperationException("数据或工具状态已变化，请重新预览。 ");
            return row.Tool;
        }).ToArray();
        importStore.SaveTools(selected);
        return selected.Length;
    }
}
