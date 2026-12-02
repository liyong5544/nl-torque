using Nl.Torque.Models;
using Nl.Torque.Services;

public static class TorqueResultTableWorkflow
{
    public static readonly string[] Headers = ["序号", "产线", "参与日常点检", "工具名称", "工具序列号", "工具类型", "目标扭矩", "上下限比例（±%）", "测量模式", "扭矩测量值", "目标角度", "角度上下限比例（±%）", "结果", "关联传感器", "测试时间"];
    public static BusinessReportTable Build(IEnumerable<TestRecord> records, IReadOnlyDictionary<long, ToolRecord> tools, IReadOnlyList<TorqueSensorProfile> sensors) => new("普通测试", Headers,
        records.Select((r, i) =>
        {
            var t = tools.GetValueOrDefault(r.ToolId);
            return new object?[] { i + 1, t?.ProductionLine, t is null ? "--" : t.InspectionEnabled ? "是" : "否", r.ToolName, r.SerialNumber, t?.Type,
                Display(r.ReportTargetValue), ToolRecord.GetTorqueTolerancePercent(r.ReportTargetValue, r.ReportLowerLimit, r.ReportUpperLimit), r.TestMode,
                Display(r.ResultValue), r.AngleTargetDegrees, r.AngleTolerancePercent, r.DisplayResult,
                TorqueUnits.AssociatedSensor($"CH{r.Channel}", sensors), BeijingClock.Normalize(r.StartedAt).DateTime };
        }).ToArray());
    private static double? Display(double? value) => value.HasValue ? TorqueUnits.Display(value.Value) : null;
}
