using Nl.Torque.SignalProcessing;
using System.Globalization;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using Nl.Torque.Models;

namespace Nl.Torque.Services;

public sealed class ToolImportDefaults
{
    public string TestMode { get; set; } = "按类型默认";
    public double ThresholdPercent { get; set; } = 20;
    public double TolerancePercent { get; set; } = 3;
    public int CalibrationDays { get; set; } = 180;
    public int FilterWindow { get; set; } = 40;
    public bool Invert { get; set; }
}

public sealed class ToolImportRow
{
    public int ExcelRow { get; init; }
    public bool Include { get; set; }
    public ToolRecord? Tool { get; init; }
    public string RawName { get; init; } = "";
    public string RawSerialNumber { get; init; } = "";
    public string Name => Tool?.Name ?? RawName;
    public string SerialNumber => Tool?.SerialNumber ?? RawSerialNumber;
    public string Action { get; init; } = "错误";
    public string Message { get; init; } = "";
    public bool IsValid => Tool is not null && Message.Length == 0;
}

public static class ToolExcelService
{
    private const string TorqueToleranceHeader = "扭矩上下限比例（±%）";
    private const string AngleTargetHeader = "目标角度";
    private const string AngleToleranceHeader = "角度上下限比例（±%）";
    public static readonly string[] Headers = ["产线", "参与日常点检", "工具名称", "工具序列号", "工具类型", "目标扭矩", "测量模式", "关联传感器", "创建时间",
        TorqueToleranceHeader, AngleTargetHeader, AngleToleranceHeader];
    private static readonly string[] RequiredImportHeaders = ["工具名称","序列号","工具类型","目标扭矩","传感器类型/通道"];

    public static void CreateTemplate(string path, ToolStore store) => Export(path, [], store);
    public static void Export(string path, IEnumerable<ToolRecord> tools, ToolStore store, string? category = null)
    {
        var records = tools.ToArray();
        var headers = Headers;
        var sensors = store.LoadSensors();
        using var book = new XLWorkbook();
        var sheet = book.AddWorksheet("工具");
        for (int col = 0; col < headers.Length; col++) sheet.Cell(1, col + 1).Value = headers[col];
        var row = 2;
        foreach (var tool in records)
        {
            var col = 1;
            sheet.Cell(row, col++).Value = tool.ProductionLine;
            sheet.Cell(row, col++).Value = tool.InspectionEnabled ? "是" : "否";
            sheet.Cell(row, col++).Value = tool.Name;
            sheet.Cell(row, col++).Value = tool.SerialNumber;
            sheet.Cell(row, col++).Value = tool.Type;
            var target = sheet.Cell(row, col++);
            target.Value = TorqueUnits.Display(tool.Target);
            target.Style.NumberFormat.Format = "0.0\" " + TorqueUnits.Symbol + "\"";
            sheet.Cell(row, col++).Value = tool.TestMode;
            sheet.Cell(row, col++).Value = TorqueUnits.AssociatedSensor(tool.Sensor, sensors);
            var created = sheet.Cell(row, col++);
            created.Value = tool.CreatedAt;
            created.Style.NumberFormat.Format = "yyyy-mm-dd hh:mm:ss";
            var torqueTolerance = sheet.Cell(row, col++);
            if (tool.TorqueTolerancePercent is double torquePercent) torqueTolerance.Value = torquePercent;
            var angleTarget = sheet.Cell(row, col++);
            if (tool.AngleTargetDegrees is double degrees) angleTarget.Value = degrees;
            else angleTarget.Value = "---";
            if (tool.AngleTolerancePercent is double anglePercent) sheet.Cell(row, col).Value = anglePercent;
            row++;
        }
        var options = book.AddWorksheet("选项");
        options.Visibility = XLWorksheetVisibility.VeryHidden;
        options.Cell(1,3).Value = TorqueUnits.Symbol;
        sheet.Range(1,1,1,headers.Length).Style.Font.Bold = true;
        sheet.Range(1,1,1,headers.Length).Style.Fill.BackgroundColor = XLColor.FromHtml("#DCEAF4");
        sheet.SheetView.FreezeRows(1);
        BusinessTableWriter.CenterAndFitColumns(sheet.Range(1, 1, row - 1, headers.Length));
        book.SaveAs(path);
    }

    public static List<ToolImportRow> Read(string path, ToolStore store, ToolImportDefaults defaults)
    {
        using var book=new XLWorkbook(path); var sheet=book.Worksheet(1); var headerRow=0; Dictionary<string,int>? columns=null;
        for (var r=1;r<=Math.Min(10,sheet.LastRowUsed()?.RowNumber()??1);r++)
        {
            var map=sheet.Row(r).CellsUsed().ToDictionary(c=>c.GetString().Trim(),c=>c.Address.ColumnNumber,StringComparer.OrdinalIgnoreCase);
            foreach (var (alias, canonical) in new[] { ("工具序列号", "序列号"), ("测量模式", "测试模式"), ("关联传感器", "传感器类型/通道"),
                ("门槛比例", "门槛比例（%）"), ("扭矩上下限比例", TorqueToleranceHeader),
                ("目标角度（°）", AngleTargetHeader), ("角度目标值", AngleTargetHeader), ("角度上下限比例", AngleToleranceHeader) })
                if (!map.ContainsKey(canonical) && map.TryGetValue(alias, out var column)) map[canonical] = column;
            if (!RequiredImportHeaders.All(map.ContainsKey)) continue;
            if (map.ContainsKey("上下限比例（±%）") || map.ContainsKey("上下限比例"))
                throw new ArgumentException($"请将旧表头“上下限比例”改为“{TorqueToleranceHeader}”后重新导入。");
            headerRow = r;
            columns = map;
            break;
        }
        if (columns is null) throw new InvalidDataException("找不到5个必填列标题。");
        var existing=store.LoadTools().GroupBy(x=>x.SerialNumber.Trim(),StringComparer.OrdinalIgnoreCase).ToDictionary(x=>x.Key,x=>x.First(),StringComparer.OrdinalIgnoreCase);
        var types=store.LoadToolTypes().Select(x=>x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase); var sensors=store.LoadSensors();
        var importedKgf=book.Worksheets.Any(w=>w.Name=="选项") && book.Worksheet("选项").Cell(1,3).GetString()=="kgf·cm";
        var rows=new List<ToolImportRow>(); var last=sheet.LastRowUsed()?.RowNumber()??headerRow;
        for (var r=headerRow+1;r<=last;r++)
        {
            string S(string h)=>columns.TryGetValue(h,out var c)?sheet.Cell(r,c).GetString().Trim():"";
            string P(string header) => columns.TryGetValue(header, out var column)
                ? ReadPercentageCell(sheet.Cell(r, column)) : "";
            if (RequiredImportHeaders.All(h=>S(h).Length==0)) continue;
            var errors=new List<string>(); var name=S("工具名称"); var serial=S("序列号"); var type=S("工具类型");
            if (name.Length==0) errors.Add("工具名称为空"); if (serial.Length==0) errors.Add("序列号为空"); if (!types.Contains(type)) errors.Add("工具类型不存在");
            var (targetText, inlineTolerance) = SplitTargetTolerance(S("目标扭矩"));
            var targetMatch = Regex.Match(targetText, @"^(.+?)\s*(N[·⋅.]m|kgf[·⋅.]cm)$", RegexOptions.IgnoreCase);
            if (!TryDouble(targetMatch.Success ? targetMatch.Groups[1].Value.Trim() : targetText,out var target) || target<=0)
                errors.Add("目标扭矩无效");
            if(targetMatch.Success ? targetMatch.Groups[2].Value.StartsWith("kgf",StringComparison.OrdinalIgnoreCase) : importedKgf)
                target *= TorqueUnits.NewtonMetresPerKgfCentimetre;
            var sensor=ResolveSensor(S("传感器类型/通道"),sensors,out var sensorError); if (sensor is null) errors.Add(sensorError);
            if (type == ToolRecord.PulseToolType) errors.Add("油压脉冲工具已归档，不能导入");
            var original=serial.Length>0&&existing.TryGetValue(serial,out var found)?found:null;
            var days=IntOr(S("标定周期（天）"),original?.CalibrationDays??defaults.CalibrationDays); var threshold=DoubleOr(S("门槛比例（%）"),original is {Target:>0}?original.Threshold/original.Target*100:defaults.ThresholdPercent);
            var importedTolerance = ReadTolerance(P(TorqueToleranceHeader), inlineTolerance, "扭矩上下限比例", errors);
            var tolerance = importedTolerance ?? original?.TorqueTolerancePercent ?? defaults.TolerancePercent;
            if(S("标定周期（天）").Length>0&&!int.TryParse(S("标定周期（天）"),out _))errors.Add("标定周期无效");
            if(S("门槛比例（%）").Length>0&&!TryDouble(S("门槛比例（%）"),out _))errors.Add("门槛比例无效");
            var mode=S("测试模式"); if (mode.Length==0) mode=defaults.TestMode=="按类型默认"?(type=="卡塔扳手"?"第一峰值":"最大值"):defaults.TestMode;
            if (mode is not ("第一峰值" or "最大值")) errors.Add("测试模式无效");
            if (days<=0||threshold<=0||threshold>100||tolerance<0||tolerance>=100) errors.Add("批量参数无效");
            var calibration=DateOr(S("标定日期"), original?.CalibrationDate??BeijingClock.Today);
            if(S("标定日期").Length>0&&NullableDate(S("标定日期")) is null)errors.Add("标定日期无效");
            var due=NullableDate(S("标定有效时间")); if (due is not null && S("标定日期").Length>0 && due.Value.Date!=calibration.AddDays(days).Date) errors.Add("标定日期、周期和有效时间不一致");
            if(S("标定有效时间").Length>0&&due is null)errors.Add("标定有效时间无效");
            if (due is not null && S("标定日期").Length==0) calibration=due.Value.AddDays(-days);
            var createdText = S("创建时间");
            var createdFromFile = columns.TryGetValue("创建时间", out var createdColumn) &&
                sheet.Cell(r, createdColumn).DataType == XLDataType.DateTime
                ? sheet.Cell(r, createdColumn).GetDateTime() : NullableDateTime(createdText);
            var created = createdFromFile ?? original?.CreatedAt ?? BeijingClock.Now.DateTime;
            if (createdText.Length > 0 && createdFromFile is null) errors.Add("创建时间无效");
            var invert=S("信号方向") switch { "反向"=>true,"正向"=>false,""=>original?.InvertTorque??defaults.Invert,_=>defaults.Invert };
            if(S("信号方向") is not ("" or "正向" or "反向"))errors.Add("信号方向无效");
            var filter=IntOr(S("滤波点数"),original?.FilterWindowSize??defaults.FilterWindow); if (MovingAverageFilter.NormalizeWindow(filter)!=filter) errors.Add("滤波点数无效");
            if(S("滤波点数").Length>0&&!int.TryParse(S("滤波点数"),out _))errors.Add("滤波点数无效");
            var preserveLimits = original is { Target: > 0 } && !importedTolerance.HasValue;
            var lower = preserveLimits ? original!.LowerLimit * (target / original.Target) : target * (1 - tolerance / 100);
            var upper = preserveLimits ? original!.UpperLimit * (target / original.Target) : target * (1 + tolerance / 100);
            var (angleTarget, angleTolerance) = ReadAngle(S(AngleTargetHeader), P(AngleToleranceHeader), original, errors);
            var participation = S("参与日常点检");
            if (participation is not ("" or "是" or "否")) errors.Add("参与日常点检须填写是或否");
            var inspectionEnabled = participation switch
            {
                "是" => true,
                "否" => false,
                _ => (!columns.ContainsKey("参与日常点检") && columns.ContainsKey("产线")) || (original?.InspectionEnabled ?? false)
            };
            var productionLine = S("产线") is { Length: > 0 } line ? line : original?.ProductionLine ?? "";
            if (inspectionEnabled && string.IsNullOrWhiteSpace(productionLine)) errors.Add("点检工具的产线不能为空");
            ToolRecord? tool = errors.Count == 0 ? new ToolRecord
            {
                Id = original?.Id ?? 0,
                InspectionEnabled = inspectionEnabled,
                ProductionLine = productionLine,
                Name = name, SerialNumber = serial, Type = type, Sensor = $"CH{sensor!.Channel}",
                TestMode = mode, Unit = "N·m", Target = target, Threshold = target * threshold / 100,
                Tolerance = preserveLimits ? original!.Tolerance * (target / original.Target) : target * tolerance / 100,
                LowerLimit = lower, UpperLimit = upper, CalibrationDays = days, CalibrationDate = calibration,
                CreatedAt = created, InvertTorque = invert, FilterWindowSize = filter,
                MeasurementDurationMs = original?.MeasurementDurationMs ?? 200, PeakSensitivity = original?.PeakSensitivity ?? .05,
                AngleTargetDegrees = angleTarget, AngleTolerancePercent = angleTolerance
            } : null;
            rows.Add(new ToolImportRow { ExcelRow=r,RawName=name,RawSerialNumber=serial,Tool=tool,Action=errors.Count>0?"错误":original is null?"新增":"更新",Include=tool is not null&&original is null,Message=string.Join("；",errors) });
        }
        foreach (var group in rows.Where(x=>x.SerialNumber.Length>0).GroupBy(x=>x.SerialNumber,StringComparer.OrdinalIgnoreCase).Where(g=>g.Count()>1))
            foreach (var item in group) { item.Include=false; rows[rows.IndexOf(item)]=new ToolImportRow { ExcelRow=item.ExcelRow,RawName=item.Name,RawSerialNumber=item.SerialNumber,Tool=null,Action="错误",Message="文件内序列号重复" }; }
        return rows;
    }

    private static string ReadPercentageCell(IXLCell cell)
    {
        if (cell.DataType == XLDataType.Number)
        {
            var format = cell.Style.NumberFormat;
            // A percent-formatted numeric cell stores a fraction, while exported numbers are percentage points.
            var usesPercent = format.NumberFormatId is 9 or 10 ||
                Regex.IsMatch(format.Format, @"(?<!\\)%(?:[^""]*""[^""]*"")*[^""]*$");
            return (cell.GetDouble() * (usesPercent ? 100 : 1)).ToString("R", CultureInfo.InvariantCulture);
        }
        return cell.GetString().Trim();
    }

    private static (string Target, string? Tolerance) SplitTargetTolerance(string text)
    {
        var parts = text.Replace("+/-", "±", StringComparison.Ordinal).Split('±', 2, StringSplitOptions.TrimEntries);
        return (parts[0], parts.Length == 2 ? parts[1] : null);
    }

    private static double? ReadTolerance(string column, string? inline, string label, List<string> errors)
    {
        double? Parse(string? text)
        {
            if (text is null) return null;
            if (TryDouble(text.Trim().TrimStart('±').TrimEnd('%', '％').Trim(), out var value) && value is >= 0 and < 100)
                return value;
            errors.Add(label + "须为 0 至小于 100%。");
            return null;
        }
        var columnValue = Parse(column.Length > 0 ? column : null);
        var inlineValue = Parse(inline);
        if (columnValue is double first && inlineValue is double second && Math.Abs(first - second) > 1e-7)
            errors.Add(label + "与目标值中的比例不一致。");
        return columnValue ?? inlineValue;
    }

    private static (double? Target, double? Tolerance) ReadAngle(string targetText, string toleranceText,
        ToolRecord? original, List<string> errors)
    {
        if (targetText == "---")
        {
            if (toleranceText.Length > 0) errors.Add("清空目标角度时请留空角度上下限比例。");
            return (null, null);
        }
        var (targetValue, inlineTolerance) = SplitTargetTolerance(targetText);
        var tolerance = ReadTolerance(toleranceText, inlineTolerance, "角度上下限比例", errors);
        var target = original?.AngleTargetDegrees;
        if (targetValue.Length > 0)
        {
            if (!TryDouble(targetValue.TrimEnd('°').Trim(), out var degrees) || degrees <= 0)
                errors.Add("目标角度须大于零。");
            else target = degrees;
        }
        if (!target.HasValue)
        {
            if (tolerance.HasValue || inlineTolerance is not null) errors.Add("填写角度上下限比例时请填写目标角度。");
            return (null, null);
        }
        var percent = tolerance ?? original?.AngleTolerancePercent ?? ToolRecord.DefaultAngleTolerancePercent;
        if (!ToolRecord.IsValidAngleRange(target.Value, percent)) errors.Add("角度目标值或上下限超出范围。");
        return (target, percent);
    }

    private static TorqueSensorProfile? ResolveSensor(string text,List<TorqueSensorProfile> sensors,out string error)
    {
        var match = Regex.Match(text, @"^CH([0-5])(?:\s*[-·]\s*\d+(?:\.\d+)?\s*N[·⋅.]m)?$", RegexOptions.IgnoreCase);
        error = "找不到关联传感器";
        return match.Success ? sensors.FirstOrDefault(x => x.Channel == int.Parse(match.Groups[1].Value)) : null;
    }
    private static bool TryDouble(string s,out double v)=>double.TryParse(s,NumberStyles.Float,CultureInfo.InvariantCulture,out v)&&double.IsFinite(v);
    private static double DoubleOr(string s,double d)=>TryDouble(s,out var v)?v:d;
    private static int IntOr(string s,int d)=>int.TryParse(s,out var v)?v:d;
    private static DateTime DateOr(string s,DateTime d)=>NullableDate(s)??d;
    private static DateTime? NullableDate(string s)=>DateTime.TryParse(s,out var d)?d.Date:null;
    private static DateTime? NullableDateTime(string s)=>DateTime.TryParse(s,out var d)?d:null;
}
