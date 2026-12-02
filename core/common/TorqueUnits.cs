using System.Globalization;

namespace Nl.Torque.Services;

// Storage, calibration and analysis always use N·m. Convert only presentation.
public static class TorqueUnits
{
    public const double NewtonMetresPerKgfCentimetre = 0.0980665;
    public static double Significant(double value, int digits = 3)
    {
        if (!double.IsFinite(value) || value == 0) return value;
        if (digits is < 1 or > 15) throw new ArgumentOutOfRangeException(nameof(digits));
        return double.Parse(value.ToString("G" + digits, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
    }
    public static double? Significant(double? value, int digits = 3) => value is { } number ? Significant(number, digits) : null;
    public static string FormatSignificant(double value, int digits = 3) => Significant(value, digits).ToString("G" + digits, CultureInfo.CurrentCulture);
    private static readonly System.Threading.AsyncLocal<bool> DisplayKgf = new();
    public static bool UseKgfCentimetres { get => DisplayKgf.Value; set => DisplayKgf.Value = value; }
    public static string Symbol => UseKgfCentimetres ? "kgf·cm" : "N·m";
    public static double Display(double nm) => UseKgfCentimetres ? nm / NewtonMetresPerKgfCentimetre : nm;
    public static double ToNewtonMetres(double value) => UseKgfCentimetres ? value * NewtonMetresPerKgfCentimetre : value;
    public static string Number(double nm, string format = "G3") => format == "G3" ? FormatSignificant(Display(nm)) : Display(nm).ToString(format, CultureInfo.CurrentCulture);
    public static string Format(double nm, string format = "G3") => $"{Number(nm, format)} {Symbol}";
    public static string SensorName(string name) => System.Text.RegularExpressions.Regex.Replace(name,
        @"(-?\d+(?:\.\d+)?)\s*N[·⋅.]m", m => double.TryParse(m.Groups[1].Value,
            NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? Format(value, "G3") : m.Value);
    public static string AssociatedSensor(string? name, IEnumerable<Nl.Torque.Models.TorqueSensorProfile> sensors)
    {
        var match=System.Text.RegularExpressions.Regex.Match(name??"", @"^CH([0-5])(?:\s*[-·]\s*\d+(?:\.\d+)?\s*N[·⋅.]m)?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if(!match.Success)return "--";
        var channel=int.Parse(match.Groups[1].Value);
        var saved=System.Text.RegularExpressions.Regex.Match(name??"", @"CH[0-5]\s*[-·]\s*(\d+(?:\.\d+)?)\s*N[·⋅.]m", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if(saved.Success&&double.TryParse(saved.Groups[1].Value,NumberStyles.Float,CultureInfo.InvariantCulture,out var savedRange))
            return $"CH{channel}·{Format(savedRange)}";
        var sensor=sensors.FirstOrDefault(s=>s.Channel==channel);
        if(sensor is null)return $"CH{channel}·--";
        var range=Math.Max(Math.Abs(sensor.RangeMinimum),Math.Abs(sensor.RangeMaximum));
        return $"CH{channel}·{Format(range)}";
    }
    internal static bool SelfTest()
    {
        var previous = UseKgfCentimetres;
        try
        {
            UseKgfCentimetres = true;
            if (Math.Abs(Display(1) - 10.197162129779) > 1e-10 || Display(-1) != -Display(1) || Display(0) != 0) return false;
            UseKgfCentimetres = false;
            return Display(12.345) == 12.345 && Symbol == "N·m";
        }
        finally { UseKgfCentimetres = previous; }
    }
}
