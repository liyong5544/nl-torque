using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Nl.Torque.Models;

namespace Nl.Torque.Services;

public static partial class PdfReportService
{
    private const int PageWidth = 1240;
    private const int PageHeight = 1754;
    private static readonly Typeface Normal = new("Microsoft YaHei UI");
    private static readonly Typeface Bold = new(new FontFamily("Microsoft YaHei UI"),
        FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    public static void Create(string path, ToolRecord tool,
        TorqueSensorProfile? sensor, IReadOnlyList<TestRecord> records)
    {
        if (records.Count == 0) throw new ArgumentException("报告记录不能为空。", nameof(records));
        if (tool.IsPulseTool || records.Any(record => record.IsPulseMeasurement))
            throw new ArgumentException("油压脉冲报告已归档。");
        var pages = new List<byte[]>();
        for (var offset = 0; offset < records.Count; offset += 50)
        {
            var pageRecords = records.Skip(offset).Take(50).ToList();
            pages.Add(RenderPage(tool, sensor, records, pageRecords, offset / 50 + 1,
                (records.Count + 49) / 50));
        }
        WritePdf(path, pages);
    }

    public static ReportStatistics Calculate(ToolRecord tool, IReadOnlyList<TestRecord> records) =>
        TorqueReportStatisticsWorkflow.Calculate(tool, records);

    private static byte[] RenderPage(ToolRecord tool, TorqueSensorProfile? sensor,
        IReadOnlyList<TestRecord> allRecords, IReadOnlyList<TestRecord> pageRecords,
        int pageNumber, int pageCount)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, PageWidth, PageHeight));
            DrawHeader(dc, pageNumber, pageCount);
            var statistics = Calculate(tool, allRecords);
            DrawBasicInformation(dc, tool, sensor, allRecords, statistics);
            DrawDataTable(dc, tool, pageRecords, (pageNumber - 1) * 50);
            DrawSignatures(dc);
        }
        return EncodePage(visual);
    }

    private static byte[] EncodePage(DrawingVisual visual)
    {
        var bitmap = new RenderTargetBitmap(PageWidth, PageHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new JpegBitmapEncoder { QualityLevel = 94 };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static void DrawHeader(DrawingContext dc, int pageNumber, int pageCount)
    {
        DrawLogo(dc);
        DrawReportMark(dc);
        DrawText(dc, "性能检测报告", 620, 50, 31, Bold, TextAlignment.Center);
        DrawText(dc, "SYSTEM CAPABILTY CALCULATION", 620, 94, 20, Bold,
            TextAlignment.Center);
        DrawText(dc, $"日期 Date: {BeijingClock.Today:yyyy-MM-dd}", 1130, 145, 16,
            Normal, TextAlignment.Right);
        if (pageCount > 1)
            DrawText(dc, $"{pageNumber} / {pageCount}", 1130, 178, 14, Normal,
                TextAlignment.Right, Brushes.Gray);
    }

    private static void DrawReportMark(DrawingContext dc)
    {
        try { var mark = new BitmapImage(new Uri("pack://application:,,,/Assets/report-torque-cal.png", UriKind.Absolute)); dc.DrawImage(mark, new Rect(940, 48, 190, 50)); } catch { }
    }

    private static void DrawLogo(DrawingContext dc)
    {
        try
        {
            var image = new BitmapImage(new Uri(
                "pack://application:,,,/Assets/company-logo.ico", UriKind.Absolute));
            dc.DrawImage(image, new Rect(72, 42, 72, 72));
        }
        catch
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0, 143, 207)), null,
                new Rect(72, 42, 72, 72));
            DrawText(dc, "NL", 108, 62, 25, Bold, TextAlignment.Center, Brushes.White);
        }
    }

    private static void DrawBasicInformation(DrawingContext dc, ToolRecord tool,
        TorqueSensorProfile? sensor, IReadOnlyList<TestRecord> records,
        ReportStatistics stats)
    {
        DrawText(dc, "基础信息 Basic Information", 72, 182, 19, Bold,
            TextAlignment.Left, new SolidColorBrush(Color.FromRgb(0, 145, 207)));
        var left = new[]
        {
            ("工具名称\nTool Name", tool.Name),
            ("工具序列号\nTool SN", tool.SerialNumber),
            ("测试模式\nTest Mode", tool.TestMode),
            ("目标值\nTarget", TorqueUnits.Format(tool.Target, "0.#####")),
            ("门槛值\nLimit", TorqueUnits.Format(tool.Threshold, "0.#####")),
            ("公差值\nTolerance", TorqueUnits.Format(tool.Tolerance, "0.#####")),
            ("最大值\nMax", TorqueUnits.Format(stats.Maximum, "0.#####")),
            ("最小值\nMin", TorqueUnits.Format(stats.Minimum, "0.#####")),
            ("样本数量\nTest Number", records.Count.ToString(CultureInfo.InvariantCulture))
        };
        var right = new[]
        {
            ("关联传感器\nAssociated Sensor", TorqueUnits.AssociatedSensor(tool.Sensor, sensor is null ? [] : [sensor])),
            ("传感器名称\nSensor Name", sensor?.DisplayName ?? "--"),
            ("量程\nRange", sensor is null ? "--" : TorqueUnits.Format(Math.Max(Math.Abs(sensor.RangeMinimum), Math.Abs(sensor.RangeMaximum)))),
            ("灵敏度\nSensitivity", sensor is null ? "--" : $"{sensor.RatedOutput:0.#####} mV/V"),
            ("精度\nAccuracy", sensor?.AccuracyPercent is double accuracy ? $"{accuracy:0.#####} %FS" : "--"),
            ("标定时间\nCalibration Time", sensor?.CalibrationDate?.ToString("yyyy-MM-dd") ?? "--"),
            ("过期时间\nExpired Time", sensor?.CalibrationValidUntil?.ToString("yyyy-MM-dd") ?? "--"),
            ("平均值\nAverage", TorqueUnits.Format(stats.Average, "0.#####")),
            ("Cm / Cmk", (stats.Cm?.ToString("F2", CultureInfo.InvariantCulture) ?? "--") + " / " + (stats.Cmk?.ToString("F2", CultureInfo.InvariantCulture) ?? "--"))
        };
        for (var i = 0; i < left.Length; i++)
        {
            DrawField(dc, 72, 228 + i * 61, 500, left[i].Item1, left[i].Item2);
            DrawField(dc, 650, 228 + i * 61, 1110, right[i].Item1, right[i].Item2);
        }
    }

    private static void DrawField(DrawingContext dc, double x1, double y, double x2,
        string label, string value)
    {
        DrawText(dc, label, x1, y, 15, Normal);
        DrawText(dc, value, x1 + 190, y + 13, 16, Normal);
        dc.DrawLine(new Pen(Brushes.Black, 1), new Point(x1 + 190, y + 43),
            new Point(x2, y + 43));
    }

    private static void DrawDataTable(DrawingContext dc, ToolRecord tool,
        IReadOnlyList<TestRecord> records, int sequenceOffset)
    {
        const double left = 72;
        const double top = 835;
        const double width = 1096;
        const double groupWidth = width / 5;
        const double headerHeight = 46;
        const double subHeaderHeight = 40;
        const double rowHeight = 55;
        var blue = new SolidColorBrush(Color.FromRgb(0, 145, 207));
        DrawText(dc, "性能检测报告（数据页）", 620, 775, 25, Bold,
            TextAlignment.Center);
        DrawText(dc, "SYSTEM CAPABILTY CALCULATION (DATA)", 620, 810, 18,
            Bold, TextAlignment.Center);
        DrawText(dc, "重复检测结果 / Reposition Accuracy Result", left, 838, 17,
            Bold, TextAlignment.Left, blue);

        for (var group = 0; group < 5; group++)
        {
            var gx = left + group * groupWidth;
            dc.DrawRectangle(blue, new Pen(Brushes.Black, 1),
                new Rect(gx, top + 28, groupWidth, headerHeight));
            DrawText(dc, $"测量数据 / Measured Data ({TorqueUnits.Symbol})", gx + 10, top + 39, 14,
                Normal, TextAlignment.Left, Brushes.White);
            var seqWidth = groupWidth * .34;
            var resultWidth = groupWidth * .34;
            var statusWidth = groupWidth - seqWidth - resultWidth;
            var columns = new[] { ("序号", seqWidth), ("结果", resultWidth), ("状态", statusWidth) };
            var cx = gx;
            foreach (var column in columns)
            {
                dc.DrawRectangle(blue, new Pen(Brushes.Black, 1),
                    new Rect(cx, top + 28 + headerHeight, column.Item2, subHeaderHeight));
                DrawText(dc, column.Item1, cx + column.Item2 / 2,
                    top + 84, 15, Normal, TextAlignment.Center, Brushes.White);
                cx += column.Item2;
            }
            for (var row = 0; row < 10; row++)
            {
                var index = group * 10 + row;
                var y = top + 28 + headerHeight + subHeaderHeight + row * rowHeight;
                dc.DrawRectangle(blue, new Pen(Brushes.Black, 1),
                    new Rect(gx, y, seqWidth, rowHeight));
                dc.DrawRectangle(Brushes.White, new Pen(Brushes.Black, 1),
                    new Rect(gx + seqWidth, y, resultWidth, rowHeight));
                dc.DrawRectangle(Brushes.White, new Pen(Brushes.Black, 1),
                    new Rect(gx + seqWidth + resultWidth, y, statusWidth, rowHeight));
                if (index >= records.Count) continue;
                var record = records[index];
                var passed = record.ResultValue >= tool.LowerLimit &&
                             record.ResultValue <= tool.UpperLimit;
                DrawText(dc, (sequenceOffset + index + 1).ToString(),
                    gx + seqWidth / 2, y + 16, 15, Normal, TextAlignment.Center,
                    Brushes.White);
                DrawText(dc, TorqueUnits.Number(record.ResultValue, "0.#####"),
                    gx + seqWidth + resultWidth / 2, y + 16, 15, Normal,
                    TextAlignment.Center);
                DrawText(dc, passed ? "OK" : "NG",
                    gx + seqWidth + resultWidth + statusWidth / 2, y + 16, 15,
                    passed ? Normal : Bold, TextAlignment.Center,
                    passed ? Brushes.Black : Brushes.Red);
            }
        }
    }

    private static void DrawSignatures(DrawingContext dc)
    {
        const double y = 1650;
        DrawText(dc, "检验员\nTester", 420, y, 15, Normal, TextAlignment.Center);
        dc.DrawLine(new Pen(Brushes.Black, 1), new Point(500, y + 38),
            new Point(720, y + 38));
        DrawText(dc, "质检复核\nQC Check", 800, y, 15, Normal, TextAlignment.Center);
        dc.DrawLine(new Pen(Brushes.Black, 1), new Point(890, y + 38),
            new Point(1110, y + 38));
    }

    private static void DrawText(DrawingContext dc, string text, double x, double y,
        double size, Typeface typeface, TextAlignment alignment = TextAlignment.Left,
        Brush? brush = null)
    {
        const double maxWidth = 420;
        var formatted = new FormattedText(text, CultureInfo.GetCultureInfo("zh-CN"),
            FlowDirection.LeftToRight, typeface, size, brush ?? Brushes.Black, 1.0)
        {
            TextAlignment = alignment,
            MaxTextWidth = maxWidth,
            Trimming = TextTrimming.CharacterEllipsis
        };
        var drawX = alignment switch
        {
            TextAlignment.Center => x - maxWidth / 2,
            TextAlignment.Right => x - maxWidth,
            _ => x
        };
        dc.DrawText(formatted, new Point(drawX, y));
    }

    private static void WritePdf(string path, IReadOnlyList<byte[]> images)
    {
        var objectCount = 2 + images.Count * 3;
        var offsets = new long[objectCount + 1];
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        void Text(string value) => writer.Write(Encoding.ASCII.GetBytes(value));
        Text("%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");
        void Begin(int id) { offsets[id] = stream.Position; Text($"{id} 0 obj\n"); }
        void End() => Text("endobj\n");
        Begin(1); Text("<< /Type /Catalog /Pages 2 0 R >>\n"); End();
        Begin(2);
        Text($"<< /Type /Pages /Count {images.Count} /Kids [");
        for (var i = 0; i < images.Count; i++) Text($"{3 + i * 3} 0 R ");
        Text("] >>\n"); End();
        for (var i = 0; i < images.Count; i++)
        {
            var pageId = 3 + i * 3;
            var imageId = pageId + 1;
            var contentId = pageId + 2;
            Begin(pageId);
            Text($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] " +
                 $"/Resources << /XObject << /Im{i} {imageId} 0 R >> >> " +
                 $"/Contents {contentId} 0 R >>\n"); End();
            Begin(imageId);
            Text($"<< /Type /XObject /Subtype /Image /Width {PageWidth} " +
                 $"/Height {PageHeight} /ColorSpace /DeviceRGB /BitsPerComponent 8 " +
                 $"/Filter /DCTDecode /Length {images[i].Length} >>\nstream\n");
            writer.Write(images[i]); Text("\nendstream\n"); End();
            var content = $"q 595 0 0 842 0 0 cm /Im{i} Do Q\n";
            Begin(contentId); Text($"<< /Length {content.Length} >>\nstream\n{content}endstream\n"); End();
        }
        var xref = stream.Position;
        Text($"xref\n0 {objectCount + 1}\n0000000000 65535 f \n");
        for (var i = 1; i <= objectCount; i++) Text($"{offsets[i]:D10} 00000 n \n");
        Text($"trailer\n<< /Size {objectCount + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
    }
}

