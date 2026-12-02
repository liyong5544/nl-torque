using Nl.Torque.Services;

public interface IReportPdfWriter
{
    Task<string> SaveAsync(PdfReportDocument document, string directory);
}

public sealed class UnavailableReportPdfWriter : IReportPdfWriter
{
    public Task<string> SaveAsync(PdfReportDocument document, string directory) =>
        throw new InvalidOperationException("本平台请使用浏览器打印功能保存 PDF。");
}
