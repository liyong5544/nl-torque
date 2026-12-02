using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Nl.Torque.Licensing;

public static partial class MachineIdentity
{
    public const string ProductId = "nl-torque-v4";
    public const int RuleVersion = 1;

    // V1 hashes UTF-8 bytes of "nl-torque-v4\nv1\n<SN>" without a final newline.
    // Preserve SN case and leading zeros. Remove only surrounding whitespace and NULs.
    public static string FromSerialNumber(string serialNumber)
    {
        ArgumentNullException.ThrowIfNull(serialNumber);
        var serial = serialNumber.Trim('\0', ' ', '\t', '\r', '\n');
        if (serial.Length is < 1 or > 32 || serial.Any(c => !char.IsAsciiLetterOrDigit(c)))
            throw new ArgumentException("EtherCAT序列号无效。", nameof(serialNumber));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{ProductId}\nv{RuleVersion}\n{serial}"));
        var hex = Convert.ToHexString(hash.AsSpan(0, 16));
        return "TQ-" + string.Join("-", Enumerable.Range(0, 8).Select(i => hex.Substring(i * 4, 4)));
    }

    // Accept pasted surrounding whitespace and lowercase, return the canonical display form.
    public static bool TryNormalize(string? input, out string machineId)
    {
        machineId = (input ?? "").Trim().ToUpperInvariant();
        if (MachineIdPattern().IsMatch(machineId)) return true;
        machineId = "";
        return false;
    }

    [GeneratedRegex(@"\ATQ-(?:[0-9A-F]{4}-){7}[0-9A-F]{4}\z", RegexOptions.CultureInvariant)]
    private static partial Regex MachineIdPattern();
}
