using Nl.Torque.Services;

// Atomic workbook publishing, without choosing a business or its destination.
public static class ReportFileWriter
{
    public static async Task<string> SaveExcelAsync(string directory, string prefix, Stream input)
    {
        Directory.CreateDirectory(directory);
        var filename = $"{prefix}_报告_{DateTimeOffset.UtcNow.ToOffset(BeijingClock.Offset):yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.xlsx";
        var destination = Path.Combine(directory, filename); var temp = destination + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { await input.CopyToAsync(file); file.Flush(true); }
            using (var file = File.OpenRead(temp)) using (var workbook = new ClosedXML.Excel.XLWorkbook(file))
                if (workbook.Worksheets.Count == 0) throw new InvalidDataException("报告内容无效。");
            File.Move(temp, destination); return destination;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
