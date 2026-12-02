using System.Globalization;
using Nl.Torque.Services;

public sealed record ReportField(string Label, string Value);
public sealed record ReportPreview(ReportField[] Fields, object[] Rows);

// Plain text only. HTML escaping and pagination belong to the view.
internal sealed class ReportPresentation(string unit)
{
    private readonly double factor = unit switch { "N·m" => 1, "kgf·cm" => 1 / TorqueUnits.NewtonMetresPerKgfCentimetre,
        _ => throw new ArgumentException("报告扭矩单位无效。") };
    public static string Text(object? value) => value is null ? "--" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "--";
    public static string Number(double? value, string format = "G3") => value is double n && double.IsFinite(n) ? TorqueUnits.Significant(n).ToString(format, CultureInfo.InvariantCulture) : "--";
    public string Torque(double? value) => value is double n && double.IsFinite(n) ? Number(n * factor, "G3") + " " + unit : "--";
    public static string Date(DateTime? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "--";
    public static string Time(DateTimeOffset value) => value.ToOffset(BeijingClock.Offset).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}
