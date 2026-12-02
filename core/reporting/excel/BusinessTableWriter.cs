using ClosedXML.Excel;

public sealed record BusinessReportTable(string Name, string[] Headers, IReadOnlyList<object?[]> Rows, string? Summary = null);

// Workbook formatting only; business workflows choose rows, columns and values.
public static class BusinessTableWriter
{
    public static byte[] Write(params BusinessReportTable[] tables)
    {
        using var book = new XLWorkbook();
        foreach (var table in tables)
        {
            if (table.Rows.Count > 1_048_575 || table.Headers.Length == 0 || table.Rows.Any(r => r.Length != table.Headers.Length)) throw new ArgumentException("表格行列无效。");
            var sheet = book.Worksheets.Add(table.Name);
            for (var c = 0; c < table.Headers.Length; c++) sheet.Cell(1, c + 1).Value = table.Headers[c];
            for (var i = 0; i < table.Rows.Count; i++) for (var c = 0; c < table.Headers.Length; c++)
            {
                var cell = sheet.Cell(i + 2, c + 1);
                switch (table.Rows[i][c])
                {
                    case double value: if (double.IsFinite(value)) cell.Value = value; break;
                    case int value: cell.Value = value; break;
                    case long value: cell.Value = value; break;
                    case DateTime value: cell.Value = value; cell.Style.DateFormat.Format = "yyyy-mm-dd hh:mm:ss"; break;
                    default: cell.Value = table.Rows[i][c]?.ToString() ?? ""; break;
                }
            }
            if (table.Summary is not null)
            {
                var summaryRow = table.Rows.Count + 3;
                sheet.Cell(summaryRow, 1).Value = table.Summary;
                var summary = sheet.Range(summaryRow, 1, summaryRow, table.Headers.Length).Merge();
                Center(summary);
            }
            sheet.Row(1).Style.Font.Bold = true;
            var used = sheet.Range(1, 1, table.Rows.Count + 1, table.Headers.Length);
            used.SetAutoFilter();
            CenterAndFitColumns(used);
            sheet.SheetView.FreezeRows(1);
        }
        using var output = new MemoryStream(); book.SaveAs(output); return output.ToArray();
    }

    internal static void CenterAndFitColumns(IXLRange table)
    {
        Center(table);
        var first = table.RangeAddress.FirstAddress;
        var last = table.RangeAddress.LastAddress;
        const double excelMaxColumnWidth = 255;
        foreach (var column in table.Worksheet.Columns(first.ColumnNumber, last.ColumnNumber))
            column.AdjustToContents(first.RowNumber, last.RowNumber, 0, excelMaxColumnWidth);
    }

    private static void Center(IXLRange range)
    {
        range.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        range.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
    }
}
