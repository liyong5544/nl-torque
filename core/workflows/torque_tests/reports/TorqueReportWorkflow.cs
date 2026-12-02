using Nl.Torque.Services;
using Nl.Torque.History;

public sealed class TorqueReportWorkflow(ToolStore store, CurveStorageSettings settings, IReportPdfWriter writer)
{
    public ReportPreview Preview(PdfReportRequest request)
    {
        var format = new ReportPresentation(request.Unit);
        if (request.TemplateOnly && request.Ids.Length != 0) throw new ArgumentException("空白模板不能包含测试记录。");
        var document = request.TemplateOnly ? null : Prepare(request, store);
        var tool = document?.Tool; var sensor = document?.Sensor; var records = document?.Records;
        var first = records?.FirstOrDefault();
        var statistics = document is null ? null : TorqueReportStatisticsWorkflow.Calculate(document.Tool, document.Records);
        var reader = new ResultHistoryReader(store);
        ReportField[] fields = [
            new("工具名称 / Tool Name", ReportPresentation.Text(first?.ToolName)),
            new("工具序列号 / Tool SN", ReportPresentation.Text(first?.SerialNumber)),
            new("测试模式 / Test Mode", ReportPresentation.Text(first?.TestMode)),
            new("目标值 / Target", format.Torque(first?.ReportTargetValue)),
            new("门槛值 / Limit", format.Torque(tool?.Threshold)),
            new("扭矩上下限比例 / Torque Tolerance", tool?.TorqueTolerancePercent is double percent ? ReportPresentation.Number(percent, "0.######") + "%" : "--"),
            new("最大值 / Max", format.Torque(statistics?.Maximum)),
            new("最小值 / Min", format.Torque(statistics?.Minimum)),
            new("样本数量 / Test Number", ReportPresentation.Text(records?.Count ?? 0)),
            new("关联传感器 / Associated Sensor", first is null ? "--" : $"CH{first.Channel}·{(sensor is null ? "--" : format.Torque(Math.Max(Math.Abs(sensor.RangeMinimum), Math.Abs(sensor.RangeMaximum))))}"),
            new("传感器名称 / Sensor Name", sensor is null ? "--" : $"扭矩-CH{sensor.Channel}-{format.Torque(Math.Max(Math.Abs(sensor.RangeMinimum), Math.Abs(sensor.RangeMaximum)))}"),
            new("量程 / Range", sensor is null ? "--" : format.Torque(Math.Max(Math.Abs(sensor.RangeMinimum), Math.Abs(sensor.RangeMaximum)))),
            new("灵敏度 / Sensitivity", sensor is null ? "--" : ReportPresentation.Text(sensor.RatedOutput) + " mV/V"),
            new("精度 / Accuracy", sensor?.AccuracyPercent is double accuracy ? ReportPresentation.Text(accuracy) + " %FS" : "--"),
            new("标定时间 / Calibration Time", ReportPresentation.Date(sensor?.CalibrationDate)),
            new("过期时间 / Expired Time", ReportPresentation.Date(sensor?.CalibrationValidUntil)),
            new("平均值 / Average", format.Torque(statistics?.Average)),
            new("Cm / Cmk", ReportPresentation.Number(statistics?.Cm) + " / " + ReportPresentation.Number(statistics?.Cmk))
        ];
        return new(fields, records is null ? [] : reader.Rows(records, (r, _) => $"CH{r.Channel}"));
    }
    public static PdfReportDocument Prepare(PdfReportRequest request, ToolStore store)
    {
        if (request.Category != "torque") throw new ArgumentException("报告类型无效。");
        var reader = new ResultHistoryReader(store);
        var records = reader.Selected(request.Ids, 10000);
        TorqueResultsWorkflow.RequireTorque(records); ResultHistoryReader.RequireOneTool(records);
        var tool = reader.Tools().GetValueOrDefault(records[0].ToolId) ?? throw new ArgumentException("工具档案不存在。");
        var sensor = store.LoadSensors().FirstOrDefault(s => s.Channel == records[0].Channel);
        return new("torque", request.Unit, tool, sensor, records);
    }
    public Task<string> SavePdfAsync(PdfReportRequest request) => writer.SaveAsync(Prepare(request, store), settings.ProductDirectory);
    public Task<string> SaveExcelAsync(Stream input) => ReportFileWriter.SaveExcelAsync(settings.ProductDirectory, "普通测试", input);
}
