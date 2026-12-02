using Nl.Torque.Models;
using Nl.Torque.Services;

// Compatibility entry for the existing combined tool API; category services own their rules.
public sealed class ToolManagementWorkflow(string storePath)
{
    private readonly TorqueToolWorkflow torque = new(storePath);
    private readonly InspectionToolWorkflow inspection = new(storePath);
    public object[] List(string? category)
    {
        if (category == "torque") return torque.List();
        if (category == "inspection") return inspection.List();
        if (!string.IsNullOrEmpty(category)) throw new ArgumentException("工具业务类型无效。");
        var store = new ToolStore(storePath, () => throw new UnauthorizedAccessException()); store.Initialize();
        return store.LoadTools().Where(t => !t.IsPulseTool).Select(ToolCatalogProjection.Tool).ToArray();
    }
    public ToolRecord Save(ToolWrite input, Action authorize) => input.InspectionEnabled ? inspection.Save(input, authorize) : torque.Save(input, authorize);
    public void Delete(long id, Action authorize, bool deleteRelatedRecords = false)
    {
        authorize();
        if (deleteRelatedRecords)
        {
            new ToolConfigurationWorkflow(storePath).Delete(id, authorize, true);
            return;
        }
        if (inspection.Records().Any(t => t.Id == id)) inspection.Delete(id, authorize);
        else torque.Delete(id, authorize);
    }
}
