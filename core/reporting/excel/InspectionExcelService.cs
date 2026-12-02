using ClosedXML.Excel;

namespace Nl.Torque.Services;

public static class InspectionExcelService
{
    public static readonly string[] Headers = ["工具名称", "工具序列号", "工具类型", "产线", "目标扭矩", "测量1", "测量2", "测量3", "点检结果", "测量模式", "关联传感器", "测试时间"];

    public static byte[] Export(IReadOnlyList<InspectionExportRow> rows, IReadOnlyList<Nl.Torque.Models.TorqueSensorProfile>? sensors = null)
    {
        using var book = new XLWorkbook();
        var sheet = book.Worksheets.Add("日常点检");
        for (var i = 0; i < Headers.Length; i++) sheet.Cell(1, i + 1).Value = Headers[i];
        var row = 2;
        foreach (var item in rows)
        {
            if (item.Measurements.Length != 3 || item.Measurements.Any(v => !double.IsFinite(v)))
                throw new ArgumentException("点检导出需要三个有效的合格测量值。");
            sheet.Cell(row, 1).Value = item.ToolName;
            sheet.Cell(row, 2).Value = item.SerialNumber;
            sheet.Cell(row, 3).Value = item.ToolType;
            sheet.Cell(row, 4).Value = item.ProductionLine;
            var target = TorqueUnits.Significant(TorqueUnits.Display(item.Target));
            sheet.Cell(row, 5).Value = target;
            sheet.Cell(row, 5).Style.NumberFormat.Format = NumberFormat(target) + "\" " + TorqueUnits.Symbol + "\"";
            for (var i = 0; i < 3; i++)
            {
                var value = TorqueUnits.Significant(TorqueUnits.Display(item.Measurements[i]));
                sheet.Cell(row, i + 6).Value = value;
                sheet.Cell(row, i + 6).Style.NumberFormat.Format = NumberFormat(value) + "\" " + TorqueUnits.Symbol + "\"";
            }
            sheet.Cell(row, 9).Value = "合格";
            sheet.Cell(row, 9).Style.Font.FontColor = XLColor.FromHtml("#159D61");
            sheet.Cell(row, 10).Value = item.Mode;
            sheet.Cell(row, 11).Value = TorqueUnits.AssociatedSensor(item.Sensor, sensors ?? []);
            if (item.InspectedAt is DateTimeOffset tested)
            {
                sheet.Cell(row, 12).Value = tested.ToOffset(BeijingClock.Offset).DateTime;
                sheet.Cell(row, 12).Style.DateFormat.Format = "yyyy-mm-dd hh:mm:ss";
            }
            else sheet.Cell(row, 12).Value = "--";
            row++;
        }
        var used = sheet.Range(1, 1, Math.Max(1, row - 1), Headers.Length);
        sheet.Range(1, 1, 1, Headers.Length).Style.Font.Bold = true;
        sheet.Range(1, 1, 1, Headers.Length).Style.Fill.BackgroundColor = XLColor.FromHtml("#EAF2F6");
        used.SetAutoFilter();
        sheet.SheetView.FreezeRows(1);
        BusinessTableWriter.CenterAndFitColumns(used);
        using var output = new MemoryStream();
        book.SaveAs(output);
        return output.ToArray();
    }

    private static string NumberFormat(double value)
    {
        if (!double.IsFinite(value) || value == 0) return "0";
        var decimals = Math.Clamp(2 - (int)Math.Floor(Math.Log10(Math.Abs(value))), 0, 15);
        return decimals == 0 ? "0" : "0." + new string('0', decimals);
    }
}
