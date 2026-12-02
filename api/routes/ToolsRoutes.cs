using Nl.Torque.Acquisition;
using System.Net;
using System.Text.Json;
using Nl.Torque.Services;
using Nl.Torque.Models;
using Nl.Torque.History;
using Nl.Torque.Sensors;

internal sealed partial class ApiRouter
{
    private async ValueTask<byte[]?> HandleToolsAsync(HttpListenerContext context, string? path, string? token, bool localOrigin)
    {
        byte[] body;
        if (path == "/api/v1/tools/serial-check" && context.Request.HttpMethod == "GET")
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            context.Response.Headers["Cache-Control"] = "no-store";
            if (!login.IsEngineer(token))
            {
                context.Response.StatusCode = 403;
                return JsonSerializer.SerializeToUtf8Bytes(new { error = "请先登录工程师账号。" });
            }
            try
            {
                if (!long.TryParse(context.Request.QueryString["id"] ?? "0", out var id))
                    throw new ArgumentException("工具编号无效。");
                var duplicate = store.HasToolSerial(context.Request.QueryString["serial"] ?? "", id);
                body = JsonSerializer.SerializeToUtf8Bytes(new { duplicate });
            }
            catch (ArgumentException error)
            {
                context.Response.StatusCode = 400;
                body = JsonSerializer.SerializeToUtf8Bytes(new { error = error.Message });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                context.Response.StatusCode = 503;
                body = JsonSerializer.SerializeToUtf8Bytes(new { error = "无法检查工具序列号，请重试。" });
            }
        }
        else if (path == "/api/v1/tools/delete" && context.Request.HttpMethod == "POST")
        {
            if (!localOrigin || context.Request.ContentLength64 is < 1 or > 4096 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json")
            { context.Response.StatusCode = 403; body = JsonSerializer.SerializeToUtf8Bytes(new { error = "请求无效。" }); }
            else if (!login.IsEngineer(token))
            { context.Response.StatusCode = 403; body = JsonSerializer.SerializeToUtf8Bytes(new { error = "请先登录工程师账号。" }); }
            else try
            {
                var input = await JsonSerializer.DeserializeAsync<ToolDeleteRequest>(context.Request.InputStream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new ArgumentException("请求无效。");
                if (torqueTests.Busy || inspection.Status.Running || inspection.Status.Phase is "saving" or "save-failed")
                    throw new InvalidOperationException("请先停止测量并处理待保存结果，再删除工具。");
                toolConfiguration.Delete(input.Id, () => RequireEngineer(token), input.DeleteRelatedRecords);
                body = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, id = input.Id });
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or JsonException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            { context.Response.StatusCode = 400; body = JsonSerializer.SerializeToUtf8Bytes(new { error = error is ArgumentException or InvalidOperationException ? error.Message : "删除失败，请检查存储状态。" }); }
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else if (path == "/api/v1/tools" && context.Request.HttpMethod == "POST")
        {
            if (!localOrigin || context.Request.ContentLength64 is < 1 or > 4096 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json")
            { context.Response.StatusCode = 403; body = []; }
            else if (!login.IsEngineer(token))
            { context.Response.StatusCode = 403; body = JsonSerializer.SerializeToUtf8Bytes(new { error = "请先登录工程师账号。" }); }
            else
            {
                try
                {
                    var input = await JsonSerializer.DeserializeAsync<ToolWrite>(context.Request.InputStream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new ArgumentException("请求无效。");
                    var tool = toolConfiguration.Save(input, () => RequireEngineer(token));
                    body = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, id = tool.Id });
                }
                catch (DuplicateToolSerialException error)
                {
                    context.Response.StatusCode = 409;
                    body = JsonSerializer.SerializeToUtf8Bytes(new { error = error.Message });
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or JsonException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                { context.Response.StatusCode = 400; body = JsonSerializer.SerializeToUtf8Bytes(new { error = error is ArgumentException or InvalidOperationException ? error.Message : error is JsonException ? "请完整填写数值参数，并检查数字格式。" : "保存失败，请检查权限与存储状态。" }); }
            }
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else { return null; }
        return body;
    }
}
