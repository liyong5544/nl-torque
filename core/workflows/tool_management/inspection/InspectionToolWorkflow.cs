using Nl.Torque.Models;
using Nl.Torque.Services;

public sealed class InspectionToolWorkflow(string storePath)
{
    public static readonly string[] Headers = ["工具名称", "工具序列号", "工具类型", "目标扭矩", "测量模式", "关联传感器", "产线", "创建时间"];
    public IReadOnlyList<ToolRecord> Records()
    {
        var store = new ToolStore(storePath, () => throw new UnauthorizedAccessException()); store.Initialize();
        return store.LoadTools().Where(t => !t.IsPulseTool && t.InspectionEnabled).ToArray();
    }
    public object[] List() => Records().Select(ToolCatalogProjection.Tool).ToArray();
    public ToolRecord Save(ToolWrite input, Action authorize)
    {
        if (!input.InspectionEnabled) throw new ArgumentException("点检工具需要启用日常点检。");
        return new ToolConfigurationWorkflow(storePath).Save(input, authorize);
    }
    public void Delete(long id, Action authorize)
    {
        authorize();
        if (!Records().Any(t => t.Id == id)) throw new ArgumentException("点检工具不存在。");
        new ToolConfigurationWorkflow(storePath).Delete(id, authorize);
    }
}
