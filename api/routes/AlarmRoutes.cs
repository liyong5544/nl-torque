using Nl.Torque.Acquisition;
using System.Net;
using System.Text.Json;
using Nl.Torque.Services;
using Nl.Torque.Models;
using Nl.Torque.History;
using Nl.Torque.Sensors;

internal sealed partial class ApiRouter
{
    private async ValueTask<byte[]?> HandleAlarmAsync(HttpListenerContext context, string? path, string? token, bool localOrigin)
    {
        byte[] body;
        if (path == "/api/v1/alarm" && context.Request.HttpMethod == "GET")
        {
            body = JsonSerializer.SerializeToUtf8Bytes(alarm.Status());
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else if (path == "/api/v1/alarm/ports" && context.Request.HttpMethod == "GET")
        {
            body = JsonSerializer.SerializeToUtf8Bytes(alarm.AvailablePorts());
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else if ((path is "/api/v1/alarm/settings" or "/api/v1/alarm/on" or "/api/v1/alarm/off") && context.Request.HttpMethod == "POST")
        {
            if (!localOrigin || !login.IsEngineer(token) || context.Request.ContentLength64 is < 1 or > 4096 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json")
            { context.Response.StatusCode = 403; body = JsonSerializer.SerializeToUtf8Bytes(new { error = "请先登录工程师账号。" }); }
            else try {
                if (path.EndsWith("/settings")) {
                    var input = await JsonSerializer.DeserializeAsync<AlarmOptions>(context.Request.InputStream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new ArgumentException("请求无效。");
                    alarm.Save(input);
                } else alarm.Set(path.EndsWith("/on"));
                body = JsonSerializer.SerializeToUtf8Bytes(alarm.Status());
            } catch (Exception error) { context.Response.StatusCode = 400; body = JsonSerializer.SerializeToUtf8Bytes(new { error = error.Message }); }
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else { return null; }
        return body;
    }
}
