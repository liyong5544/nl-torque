using Nl.Torque.Models;
using Nl.Torque.Services;

public static class TorqueResultTableWorkflow
{
    public static readonly string[] Headers = ["工具名称", "工具序列号", "工具类型", "产线", "目标扭矩", "上限", "下限", "测量模式", "测量值", "结果", "关联传感器", "测试时间"];
    public static BusinessReportTable Build(IEnumerable<TestRecord> records, IReadOnlyDictionary<long, ToolRecord> tools, IReadOnlyList<TorqueSensorProfile> sensors) => new("普通测试", Headers,
        records.Select(r => { var t = tools.GetValueOrDefault(r.ToolId); return new object?[] { r.ToolName, r.SerialNumber, t?.Type, t?.ProductionLine,
            Display(r.ReportTargetValue), Display(r.ReportUpperLimit), Display(r.ReportLowerLimit), r.TestMode, Display(r.ResultValue), r.DisplayResult, TorqueUnits.AssociatedSensor($"CH{r.Channel}", sensors), BeijingClock.Normalize(r.StartedAt).DateTime }; }).ToArray());
    private static double? Display(double? value) => value.HasValue ? TorqueUnits.Display(value.Value) : null;
}
