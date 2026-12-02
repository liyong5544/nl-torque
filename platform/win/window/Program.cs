using System.Diagnostics;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        const string Address = "http://127.0.0.1:18766/";
        if (args.Length != 1 || !int.TryParse(args[0], out int backendId))
            return 1;

        using var backend = Process.GetProcessById(backendId);
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        using var window = new Form
        {
            Text = "高精度扭矩检测系统",
            StartPosition = FormStartPosition.CenterScreen,
            ClientSize = new Size(1200, 760),
            MinimumSize = new Size(760, 480),
            WindowState = FormWindowState.Maximized
        };
        using var browser = new WebView2 { Dock = DockStyle.Fill };
        window.Controls.Add(browser);
        using var backendMonitor = new System.Windows.Forms.Timer { Interval = 500 };
        bool allowClose = false;
        bool closeRequested = false;
        int result = 0;

        backendMonitor.Tick += (_, _) =>
        {
            if (!backend.HasExited) return;
            allowClose = true;
            window.Close();
        };
        window.FormClosing += async (_, eventArgs) =>
        {
            if (allowClose || eventArgs.CloseReason != CloseReason.UserClosing) return;
            eventArgs.Cancel = true;
            if (closeRequested || browser.CoreWebView2 is null) return;

            closeRequested = true;
            try
            {
                await browser.CoreWebView2.ExecuteScriptAsync(
                    "if (typeof exitTorqueSystem === 'function' && !document.querySelector('.exit-dialog[open]')) exitTorqueSystem()");
            }
            catch (InvalidOperationException) when (window.IsDisposed) { }
            finally { closeRequested = false; }
        };
        window.Shown += async (_, _) =>
        {
            try
            {
                var data = Environment.GetEnvironmentVariable("NL_V3_DATA_DIR")
                    ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "data"));
                var profile = Path.Combine(data, "runtime", "WebView2");
                var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
                await browser.EnsureCoreWebView2Async(environment);
                await browser.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                    "if (location.origin === 'http://127.0.0.1:18766') document.addEventListener('DOMContentLoaded', () => { document.documentElement.dataset.nativeWindow = 'true'; });");
                browser.Source = new Uri(Address);
            }
            catch (Exception error)
            {
                result = 1;
                allowClose = true;
                MessageBox.Show(window, error.Message, window.Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                window.Close();
            }
        };

        backendMonitor.Start();
        Application.Run(window);
        return result;
    }
}
