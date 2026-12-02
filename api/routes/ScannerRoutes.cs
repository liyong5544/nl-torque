using Nl.Torque.Acquisition;
using System.Net;
using System.Text.Json;
using Nl.Torque.Services;
using Nl.Torque.Models;
using Nl.Torque.History;
using Nl.Torque.Sensors;

internal sealed partial class ApiRouter
{
    private async ValueTask<byte[]?> HandleScannerAsync(HttpListenerContext context, string? path, string? token, bool localOrigin)
    {
        byte[] body;
        if (path == "/api/v1/scanner/devices" && context.Request.HttpMethod == "GET")
        {
            try
            {
                body = JsonSerializer.SerializeToUtf8Bytes(scannerWorkflow.Status());
            }
            catch (Exception error) { Console.Error.WriteLine(error.Message); context.Response.StatusCode=503; body=JsonSerializer.SerializeToUtf8Bytes(new { error="无法读取扫码枪接收器。" }); }
            context.Response.ContentType="application/json; charset=utf-8";
        }
        else if (path == "/api/v1/scanner/events" && context.Request.HttpMethod == "GET")
        {
            var after = long.TryParse(context.Request.QueryString["after"], out var n) && n >= 0 ? n : 0;
            body = JsonSerializer.SerializeToUtf8Bytes(scannerWorkflow.Events(after));
            context.Response.ContentType="application/json; charset=utf-8";
        }
        else if (path == "/api/v1/scanner/enabled" && context.Request.HttpMethod == "POST")
        {
            context.Response.ContentType="application/json; charset=utf-8";
            if (!localOrigin || !login.IsEngineer(token) || context.Request.ContentLength64 is < 1 or > 4096 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json") { context.Response.StatusCode=403; body=JsonSerializer.SerializeToUtf8Bytes(new { error="请先登录工程师账号。" }); }
            else try { using var doc=await JsonDocument.ParseAsync(context.Request.InputStream); var enabled=doc.RootElement.GetProperty("enabled").GetBoolean(); scannerWorkflow.SetEnabled(enabled, () => RequireEngineer(token)); body=JsonSerializer.SerializeToUtf8Bytes(new { enabled }); }
            catch(Exception e) { context.Response.StatusCode=400; body=JsonSerializer.SerializeToUtf8Bytes(new { error=e.Message }); }
        }
        else if (path == "/api/v1/scanner/select" && context.Request.HttpMethod == "POST")
        {
            if (!localOrigin || !login.IsEngineer(token)) { context.Response.StatusCode=403; body=JsonSerializer.SerializeToUtf8Bytes(new { error="请先登录工程师账号。" }); }
            else try
            {
                if (scanner is null) throw new InvalidOperationException("本平台暂不支持独立 HID 接收器。");
                if(context.Request.ContentLength64 is < 1 or > 8192 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json") throw new ArgumentException("请求无效。");
                var input=await JsonSerializer.DeserializeAsync<ScannerSelectRequest>(context.Request.InputStream,new JsonSerializerOptions { PropertyNameCaseInsensitive=true }) ?? throw new ArgumentException("请求无效。");
                scannerWorkflow.SelectDevice(input.Path, () => RequireEngineer(token));
                body=JsonSerializer.SerializeToUtf8Bytes(new { ok=true });
            }
            catch(Exception error) when(error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or JsonException or System.ComponentModel.Win32Exception)
            { context.Response.StatusCode=400; body=JsonSerializer.SerializeToUtf8Bytes(new { error=error is ArgumentException or InvalidOperationException?error.Message:"保存接收器失败。" }); }
            context.Response.ContentType="application/json; charset=utf-8";
        }
        else if (path == "/api/v1/tools/resolve-scan" && context.Request.HttpMethod == "POST")
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            if (!localOrigin || context.Request.ContentLength64 is < 1 or > 4096 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json")
            { context.Response.StatusCode = 403; body = JsonSerializer.SerializeToUtf8Bytes(new { error = "请求无效。" }); }
            else try
            {
                using var input = await JsonDocument.ParseAsync(context.Request.InputStream);
                body = JsonSerializer.SerializeToUtf8Bytes(scannerWorkflow.ResolveTool(input.RootElement.GetProperty("serial").GetString() ?? "", input.RootElement.GetProperty("purpose").GetString() ?? ""));
            }
            catch (Exception error) { context.Response.StatusCode = error is ArgumentException or JsonException ? 400 : 503; body = JsonSerializer.SerializeToUtf8Bytes(new { error = error is ArgumentException ? error.Message : "读取工具数据失败，请重试。" }); }
        }
        else { return null; }
        return body;
    }
}
