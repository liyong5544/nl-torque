using System.IO.Compression;
using ClosedXML.Excel;
using Nl.Torque.Services;

public sealed record SelectedImport(int Row, string Action);
public sealed class ImportRequest
{
    public string Content { get; set; } = "";
    public List<SelectedImport> Selected { get; set; } = [];
}

public static class ToolExcelBridge
{
    private const int MaxBytes = 5 * 1024 * 1024;
    private static string TemporaryPath()
    {
        var data = Environment.GetEnvironmentVariable("NL_V3_DATA_DIR") ?? Path.Combine(AppContext.BaseDirectory,"data");
        var directory = Path.Combine(data,"runtime","temp");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory,"tool-"+Guid.NewGuid().ToString("N")+".xlsx");
    }
    public static List<ToolImportRow> Read(string encoded, ToolStore store)
    {
        if (string.IsNullOrEmpty(encoded) || encoded.Length > 7 * 1024 * 1024) throw new ArgumentException("文件为空或超过 5 MB。");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new ArgumentException("文件格式无效。"); }
        if (bytes.Length > MaxBytes || bytes.Length == 0) throw new ArgumentException("文件为空或超过 5 MB。");
        using (var stream = new MemoryStream(bytes))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
        {
            if (archive.Entries.Count > 3000 || archive.Entries.Sum(e => e.Length) > 50L * 1024 * 1024)
                throw new InvalidDataException("表格内容过大。 ");
        }
        var path = TemporaryPath();
        try
        {
            File.WriteAllBytes(path, bytes);
            var pulseSerials = store.LoadTools().Where(t => t.IsPulseTool).Select(t => t.SerialNumber).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return ToolExcelService.Read(path, store, new ToolImportDefaults()).Select(row =>
                row.Tool?.IsPulseTool == true || pulseSerials.Contains(row.SerialNumber)
                    ? new ToolImportRow { ExcelRow = row.ExcelRow, RawName = row.Name, RawSerialNumber = row.SerialNumber, Message = "油压脉冲工具已归档，不能导入。" }
                    : row).ToList();
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }
    public static byte[] Export(ToolStore store, string? category = null, bool template = false)
    {
        var path = TemporaryPath();
        try
        {
            if (template) ToolExcelService.CreateTemplate(path, store);
            else ToolExcelService.Export(path, store.LoadTools().Where(t => !t.IsPulseTool && (category != "inspection" || t.InspectionEnabled)), store);
            return File.ReadAllBytes(path);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }
}
