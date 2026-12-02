using Nl.Torque.Acquisition;
using System.Net;
using System.Text.Json;
using Nl.Torque.Services;
using Nl.Torque.Models;
using Nl.Torque.History;
using Nl.Torque.Sensors;

internal sealed partial class ApiRouter
{
    private ValueTask<byte[]?> HandleSystemAsync(HttpListenerContext context, string? path, string? token, bool localOrigin)
    {
        byte[] body;
        if (path == "/api/v1/shutdown" && context.Request.HttpMethod == "POST")
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            if (!localOrigin || context.Request.ContentType?.Split(';')[0].Trim() != "application/json")
            { context.Response.StatusCode = 403; body = JsonSerializer.SerializeToUtf8Bytes(new { error = "请求无效。" }); }
            else { dailyArchive.RunForShutdown(); body = JsonSerializer.SerializeToUtf8Bytes(new { ok = true }); shutdownRequested = true; }
        }
        else { return ValueTask.FromResult<byte[]?>(null); }
        return ValueTask.FromResult<byte[]?>(body);
    }
}
