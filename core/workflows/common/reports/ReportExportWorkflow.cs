using Nl.Torque.Services;

// Preserve the HTTP contract while forwarding to the owning business workflow.
public sealed class ReportExportWorkflow(ToolStore store, CurveStorageSettings settings, IReportPdfWriter writer)
{
    private readonly TorqueReportWorkflow torque = new(store, settings, writer);
    public ReportPreview Preview(PdfReportRequest request)
    {
        if (request.Ids is null || request.Ids.Length > 10000) throw new ArgumentException("最多选择 10000 条记录。");
        return request.Category switch
        {
            "torque" => torque.Preview(request),
            _ => throw new ArgumentException("报告类型无效。")
        };
    }
    public Task<string> SavePdfAsync(PdfReportRequest request) => request.Category switch
    {
        "torque" => torque.SavePdfAsync(request),
        _ => throw new ArgumentException("报告类型无效。")
    };
    public Task<string> SaveExcelAsync(string? category, Stream input) => category switch
    {
        "torque" => torque.SaveExcelAsync(input),
        _ => throw new ArgumentException("报告类型无效。")
    };
}
