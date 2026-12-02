using Nl.Torque.Services;

// Atomic workbook publishing, without choosing a business or its destination.
public static class ReportFileWriter
{
    public static async Task<string> SaveExcelAsync(string directory, string prefix, Stream input)
    {
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { await input.CopyToAsync(file); file.Flush(true); }
            using (var file = File.OpenRead(temp)) using (var workbook = new ClosedXML.Excel.XLWorkbook(file))
                if (workbook.Worksheets.Count == 0) throw new InvalidDataException("报告内容无效。");
            return Publish(temp, directory, prefix, "xlsx");
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public static string Publish(string temporary, string directory, string name, string extension)
    {
        var stem = $"{name}_{BeijingClock.Now:yyyyMMdd_HHmmss}";
        for (var copy = 0; ; copy++)
        {
            var suffix = copy == 0 ? "" : $"_{copy + 1}";
            var destination = Path.Combine(directory, $"{stem}{suffix}.{extension}");
            try { File.Move(temporary, destination); return destination; }
            catch (IOException) when (File.Exists(destination)) { }
        }
    }

}
