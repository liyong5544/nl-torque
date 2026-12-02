using Nl.Torque.Models;
using Nl.Torque.Services;

public sealed class ToolConfigurationWorkflow(string storePath)
{
    public static MeasurementLimits Preview(LimitPreviewRequest input)
    {
        var target = MeasurementInput.NewtonMetres(input.Target, input.Unit);
        if (target <= 0 || !double.IsFinite(input.Tolerance) || input.Tolerance < 0 || input.Tolerance >= 100)
            throw new ArgumentException("请输入有效的目标扭矩和扭矩上下限比例（0 至小于 100%）。");
        var limits = new MeasurementLimits(target * (1 - input.Tolerance / 100), target * (1 + input.Tolerance / 100));
        if (!double.IsFinite(limits.Upper)) throw new ArgumentException("测试参数超出范围。");
        return limits;
    }
    public ToolRecord Save(ToolWrite input, Action authorize)
    {
        authorize();
        var target = MeasurementInput.NewtonMetres(input.Target, input.Unit);
        var limits = Preview(new() { Target = input.Target, Tolerance = input.Tolerance, Unit = input.Unit });
        if (input.Id < 0 || string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 128 || string.IsNullOrWhiteSpace(input.Serial) || input.Serial.Length > 128 || (string.IsNullOrWhiteSpace(input.Type) || input.Type.Length > 128 || input.Type == ToolRecord.PulseToolType) || input.Channel is < 0 or > 5 || input.Mode is not ("第一峰值" or "最大值") || !double.IsFinite(input.Target) || input.Target <= 0 || !double.IsFinite(input.ThresholdPercent) || input.ThresholdPercent <= 0 || input.ThresholdPercent > 100 || !double.IsFinite(input.Tolerance) || input.Tolerance < 0 || input.Tolerance >= 100 || input.CalibrationDays < 1 || input.Filter is not (1 or 5 or 10 or 20 or 40 or 50))
            throw new ArgumentException("请检查工具名称、编号、类型、传感器和测试参数。");
        var writeStore = new ToolStore(storePath, authorize);
        writeStore.Initialize();
        if (!writeStore.LoadToolTypes().Any(x => string.Equals(x.Name, input.Type, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("工具类型不存在。 ");
        if (!writeStore.LoadSensors().Any(x => x.Channel == input.Channel)) throw new ArgumentException("请先配置对应通道的传感器。");
        var tool = input.Id == 0 ? new ToolRecord() : writeStore.LoadTools().FirstOrDefault(x => x.Id == input.Id) ?? throw new ArgumentException("工具不存在，请刷新列表。");
        if (tool.IsPulseTool) throw new ArgumentException("该工具已归档。");
        if (input.ProductionLine is null || input.ProductionLine.Length > 128 || (input.InspectionEnabled && string.IsNullOrWhiteSpace(input.ProductionLine))) throw new ArgumentException("参与点检时请填写产线名称。 ");
        tool.InspectionEnabled = input.InspectionEnabled; tool.ProductionLine = input.ProductionLine.Trim();
        tool.Name = input.Name.Trim(); tool.SerialNumber = input.Serial.Trim(); tool.Type = input.Type;
        tool.Sensor = $"CH{input.Channel}"; tool.TestMode = input.Mode; tool.Unit = "N·m";
        if (input.MeasurementDurationMs is not (100 or 200 or 500) || !Nl.Torque.SignalProcessing.FirstPeakTorqueAlgorithm.IsValidSensitivity(input.PeakSensitivity)) throw new ArgumentException("持续时间或峰值灵敏度无效。");
        tool.MeasurementDurationMs = input.MeasurementDurationMs; tool.PeakSensitivity = input.PeakSensitivity;
        tool.Target = target; tool.Threshold = target * input.ThresholdPercent / 100;
        tool.Tolerance = input.Tolerance; tool.LowerLimit = limits.Lower;
        tool.UpperLimit = limits.Upper;
        if (input.Angle is { } angle)
        {
            tool.AngleTargetDegrees = angle.TargetDegrees;
            tool.AngleTolerancePercent = angle.TolerancePercent ??
                (input.Id == 0 && angle.TargetDegrees.HasValue ? ToolRecord.DefaultAngleTolerancePercent : null);
        }
        tool.CalibrationDays = input.CalibrationDays; tool.FilterWindowSize = input.Filter; tool.InvertTorque = input.Invert;
        if (!double.IsFinite(tool.Threshold) || !double.IsFinite(tool.UpperLimit) || !double.IsFinite(tool.LowerLimit)) throw new ArgumentException("测试参数超出范围。");
        writeStore.SaveTool(tool);
        return tool;
    }
    public void Delete(long id, Action authorize, bool deleteRelatedRecords = false)
    {
        authorize();
        if (id <= 0) throw new ArgumentException("工具编号无效。");
        var writeStore = new ToolStore(storePath, authorize);
        writeStore.Initialize();
        var tool = writeStore.LoadTools().SingleOrDefault(t => t.Id == id) ?? throw new InvalidOperationException("工具不存在或已被删除。");
        if (tool.IsPulseTool) throw new InvalidOperationException("该工具已归档。");
        if (deleteRelatedRecords)
        {
            var recordIds = writeStore.QueryHistory(toolId: id, limit: int.MaxValue).Select(record => record.Id);
            writeStore.DeleteTestRecords(recordIds);
            new InspectionResultStore(storePath).DeleteForTool(id);
        }
        writeStore.DeleteTool(id);
    }
}
