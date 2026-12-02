using System.Diagnostics;

internal static class BrowserLauncher
{
    internal static void Open()
    {
        const string address = BackendHost.DefaultAddress;
        var executable = Environment.GetEnvironmentVariable("NL_V3_BROWSER");
        if (string.IsNullOrWhiteSpace(executable)) executable = PlatformServicesFactory.DefaultBrowser;
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        var name = Path.GetFileName(executable);
        if (name is "chromium" or "chromium-browser" or "google-chrome")
        {
            start.ArgumentList.Add("--kiosk");
            start.ArgumentList.Add("--no-first-run");
            var profile = Environment.GetEnvironmentVariable("NL_V3_BROWSER_PROFILE");
            if (!string.IsNullOrWhiteSpace(profile)) start.ArgumentList.Add("--user-data-dir=" + profile);
        }
        start.ArgumentList.Add(address);
        Process.Start(start);
    }
}
