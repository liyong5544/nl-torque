using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

internal sealed partial class ApiRouter
{
    private static readonly JsonSerializerOptions LicenseJsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private async ValueTask<byte[]?> HandleLicenseAsync(HttpListenerContext context, string? path, string? token, bool localOrigin)
    {
        if (path != "/api/v1/license") return null;
        context.Response.ContentType = "application/json; charset=utf-8";
        if (context.Request.HttpMethod == "GET")
            return JsonSerializer.SerializeToUtf8Bytes(installedLicense.Read(acquisition.MachineId, DateTimeOffset.UtcNow), LicenseJsonOptions);
        if (context.Request.HttpMethod != "POST") return null;
        if (!localOrigin)
        {
            context.Response.StatusCode = 403;
            return JsonSerializer.SerializeToUtf8Bytes(new { error = "请从本机软件导入许可证。" });
        }
        if (context.Request.ContentType?.Split(';')[0].Trim() != "application/json" || context.Request.ContentLength64 > 16384)
        {
            context.Response.StatusCode = 400;
            return JsonSerializer.SerializeToUtf8Bytes(new { error = "请选择不超过 16 KiB 的 .lic 授权文件。" });
        }
        try
        {
            using var input = new MemoryStream();
            var buffer = new byte[4096];
            int count;
            while ((count = await context.Request.InputStream.ReadAsync(buffer)) > 0)
            {
                if (input.Length + count > 16384) throw new FormatException("许可证文件超过 16 KiB。");
                input.Write(buffer, 0, count);
            }
            var status = installedLicense.Import(input.ToArray(), acquisition.MachineId, DateTimeOffset.UtcNow);
            acquisition.RefreshAuthorization();
            if (!status.Authorized)
            {
                context.Response.StatusCode = 409;
                return JsonSerializer.SerializeToUtf8Bytes(new { error = status.Reason, licenseStatus = status }, LicenseJsonOptions);
            }
            return JsonSerializer.SerializeToUtf8Bytes(status, LicenseJsonOptions);
        }
        catch (Exception error) when (error is FormatException or JsonException or CryptographicException or ArgumentException)
        {
            context.Response.StatusCode = 400;
            return JsonSerializer.SerializeToUtf8Bytes(new { error = "导入失败。" + error.Message });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            context.Response.StatusCode = 500;
            return JsonSerializer.SerializeToUtf8Bytes(new { error = "许可证保存失败，请检查本机数据目录的访问权限。" });
        }
    }
}
