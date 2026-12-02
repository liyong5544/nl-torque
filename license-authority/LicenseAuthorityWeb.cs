using System.Security.Cryptography;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;

namespace Nl.Torque.LicenseAuthority;

internal static class LicenseAuthorityWeb
{
    internal static async Task RunAsync(string root, string passwordFile, int port)
    {
        if (port is < 1024 or > 65535) throw new ArgumentException("端口需要在 1024–65535 之间。");
        root = Path.GetFullPath(root);
        if (await TryReuseAsync(root, port)) return;
        using var authority = new LicenseIssuingService(root);
        if (File.Exists(passwordFile))
        {
            try { authority.Unlock(File.ReadAllText(passwordFile).Trim()); }
            catch (Exception error) when (error is CryptographicException or ArgumentException)
            { Console.WriteLine("自动解锁失败，请在网页中输入正确口令。"); }
        }
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [], WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
        });
        builder.Logging.AddFilter("Microsoft.Extensions.Hosting.Internal.Host", LogLevel.Critical);
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 16384);
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
            var host = context.Request.Host;
            if (host.Port != port || host.Host is not ("127.0.0.1" or "localhost"))
            { context.Response.StatusCode = 403; return; }
            if (context.Request.Path.StartsWithSegments("/api") && context.Request.Path != "/api/status")
            {
                if (context.Request.Headers["X-Authority-Token"] != token)
                { context.Response.StatusCode = 403; return; }
            }
            if (context.Request.Method == "POST" && context.Request.Headers.Origin != $"http://{host}")
            { context.Response.StatusCode = 403; return; }
            try { await next(context); }
            catch (Exception error) when (error is ArgumentException or FormatException or JsonException or InvalidOperationException or CryptographicException)
            {
                context.Response.StatusCode = 400;
                await context.Response.WriteAsJsonAsync(new { error = error is CryptographicException ? "私钥解锁失败，请检查加密口令。" : error.Message });
            }
            catch (KeyNotFoundException)
            { context.Response.StatusCode = 404; await context.Response.WriteAsJsonAsync(new { error = "签发记录不存在。" }); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { context.Response.StatusCode = 500; await context.Response.WriteAsJsonAsync(new { error = "文件读写失败，请检查密钥和 CSV 记录目录。" }); }
        });
        app.UseDefaultFiles();
        app.UseStaticFiles();
        app.MapGet("/api/status", () => new { authority.KeyId, authority.Unlocked, token, recordsPath = Path.Combine(root, "records", "issuance.csv") });
        app.MapPost("/api/unlock", (UnlockRequest request) => { authority.Unlock(request.Password); return Results.Ok(new { unlocked = true }); });
        app.MapPost("/api/lock", () => { authority.Lock(); return Results.Ok(new { unlocked = false }); });
        app.MapGet("/api/licenses", () => authority.List());
        app.MapPost("/api/licenses", (IssueRequest request) =>
        {
            var payload = authority.Issue(request);
            return Results.Ok(new { payload.LicenseId, payload.CustomerName, payload.MachineId, payload.IssuedAt, payload.ExpiresAt, payload.Features });
        });
        app.MapGet("/api/licenses/{id}/download", (string id) => Results.File(authority.Read(id), "application/octet-stream", id + ".lic"));
        app.MapGet("/api/backups", () => authority.ListBackups());
        app.MapPost("/api/backups/restore", (RestoreRequest request) =>
        {
            if (!request.Confirm) return Results.BadRequest(new { error = "请确认恢复签发记录。" });
            authority.RestoreBackup(request.Name);
            return Results.Ok(new { restored = true });
        });
        app.MapGet("/api/records.csv", () => Results.File(authority.ReadCsv(), "text/csv; charset=utf-8", "issuance.csv"));
        try { await app.StartAsync(); }
        catch (IOException error) when (error.InnerException is Microsoft.AspNetCore.Connections.AddressInUseException)
        {
            if (await TryReuseAsync(root, port)) return;
            throw new IOException($"端口 {port} 已被其他程序占用，请指定其他端口启动授权工具。");
        }
        var url = $"http://127.0.0.1:{port}/";
        Console.WriteLine("授权签发网页 " + url);
        OpenBrowser(url);
        await app.WaitForShutdownAsync();
    }
    private static async Task<bool> TryReuseAsync(string root, int port)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        try
        {
            using var response = await client.GetAsync($"http://127.0.0.1:{port}/api/status");
            if (!response.IsSuccessStatusCode) return false;
            using var status = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var expected = SigningKeyVault.Read(Path.Combine(root, "signing-key.encrypted.json"));
            if (!status.RootElement.TryGetProperty("keyId", out var id) || id.GetString() != expected.KeyId ||
                !status.RootElement.TryGetProperty("recordsPath", out var records) || records.ValueKind != JsonValueKind.String ||
                !string.Equals(Path.GetFullPath(records.GetString()!), Path.Combine(root, "records", "issuance.csv"),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return false;
            var url = $"http://127.0.0.1:{port}/";
            Console.WriteLine("授权工具已在运行，正在打开 " + url);
            OpenBrowser(url);
            return true;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException or IOException or ArgumentException or InvalidOperationException)
        { return false; }
    }

    private static void OpenBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        { Console.WriteLine("请在浏览器中打开 " + url); }
    }

    private sealed record RestoreRequest(string Name, bool Confirm);
    private sealed record UnlockRequest(string Password);
}
