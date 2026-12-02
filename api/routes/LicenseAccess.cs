using Nl.Torque.Licensing;

internal sealed partial class ApiRouter
{
    private static string? RequiredLicense(string? path, string method)
    {
        if (method == "GET") return path == "/api/v1/sensors/live" ? LicenseFeatures.Acquisition : null;
        if (method != "POST") return null;
        if (path?.StartsWith("/api/v1/calibration/", StringComparison.Ordinal) == true) return LicenseFeatures.Calibration;
        return path switch
        {
            "/api/v1/tests/start" or "/api/v1/tests/resume" or "/api/v1/inspection/start" => LicenseFeatures.TorqueTest,
            "/api/v1/sensors" => LicenseFeatures.Calibration,
            "/api/v1/sensors/read" or "/api/v1/acquisition/reconnect" or "/api/v1/acquisition/enter-op" => LicenseFeatures.Acquisition,
            _ => null
        };
    }
}
