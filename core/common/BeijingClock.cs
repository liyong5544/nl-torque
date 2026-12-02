using System.Globalization;

namespace Nl.Torque.Services;

public static class BeijingClock
{
    public static readonly TimeSpan Offset = TimeSpan.FromHours(8);

    public static DateTimeOffset Now => DateTimeOffset.UtcNow.ToOffset(Offset);
    public static DateTime Today => Now.Date;

    public static DateTimeOffset Normalize(DateTimeOffset value) =>
        value.ToOffset(Offset);

    public static DateTimeOffset Normalize(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => new DateTimeOffset(value, TimeSpan.Zero).ToOffset(Offset),
        DateTimeKind.Local => new DateTimeOffset(value).ToOffset(Offset),
        _ => new DateTimeOffset(value, Offset)
    };

    public static string ToIsoString(DateTimeOffset value) =>
        Normalize(value).ToString("O", CultureInfo.InvariantCulture);

    public static string ToIsoString(DateTime value) =>
        Normalize(value).ToString("O", CultureInfo.InvariantCulture);

    public static DateTimeOffset Parse(string value)
    {
        var text = value.Trim();
        if (HasExplicitOffset(text) && DateTimeOffset.TryParse(text,
                CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces,
                out var timestamp))
            return Normalize(timestamp);
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces, out var legacy))
            return new DateTimeOffset(DateTime.SpecifyKind(legacy,
                DateTimeKind.Unspecified), Offset);
        throw new FormatException($"Invalid timestamp: {value}");
    }

    private static bool HasExplicitOffset(string value) =>
        value.EndsWith('Z') ||
        value.Length >= 6 && (value[^6] == '+' || value[^6] == '-') &&
        char.IsDigit(value[^5]) && char.IsDigit(value[^4]) &&
        value[^3] == ':' && char.IsDigit(value[^2]) && char.IsDigit(value[^1]);
}
