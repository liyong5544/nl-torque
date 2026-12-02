using Nl.Torque.Acquisition;
using System.Net;
using System.Text.Json;
using Nl.Torque.Services;
using Nl.Torque.Models;
using Nl.Torque.History;
using Nl.Torque.Sensors;

internal sealed partial class ApiRouter
{
    private async ValueTask<byte[]?> HandleSensorsAsync(HttpListenerContext context, string? path, string? token, bool localOrigin)
    {
        byte[] body;
        if (path == "/api/v1/sensors/live" && context.Request.HttpMethod == "GET")
        {
            try
            {
                if (!int.TryParse(context.Request.QueryString["channel"], out var channel) || channel is < 0 or > 5 ||
                    !long.TryParse(context.Request.QueryString["after"], out var after) || after < 0 ||
                    !long.TryParse(context.Request.QueryString["statisticsAfter"] ?? "0", out var statisticsAfter) || statisticsAfter is < 0 or long.MaxValue)
                    throw new ArgumentException("通道或采样位置无效。");
                var snapshot = acquisition.ReadStatus();
                var gaps = JsonSerializer.Deserialize<SensorLiveBuffer.DisplayGap[]>(context.Request.QueryString["gaps"] ?? "[]", new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (gaps is null || gaps.Length > 100 || gaps.Any(g => g is null || g.After < 0 || g.Through < g.After)) throw new ArgumentException("显示暂停范围无效。");
                store.Initialize();
                var sensor = store.LoadSensors().FirstOrDefault(s => s.Channel == channel);
                body = JsonSerializer.SerializeToUtf8Bytes(sensorLive.Read(channel, after, snapshot.State == 1, snapshot.ReadyMask, sensor, statisticsAfter, gaps), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            }
            catch (Exception error)
            {
                context.Response.StatusCode = error is ArgumentException or JsonException ? 400 : 503;
                body = JsonSerializer.SerializeToUtf8Bytes(new { error = error is ArgumentException ? error.Message : error is JsonException ? "显示暂停范围无效。" : "采样数据不可用。" });
            }
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else if (path == "/api/v1/sensors/delete" && context.Request.HttpMethod == "POST")
        {
            if (!localOrigin || context.Request.ContentLength64 is < 1 or > 4096 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json")
            { context.Response.StatusCode = 403; body = JsonSerializer.SerializeToUtf8Bytes(new { error = "请求无效。" }); }
            else if (!login.IsEngineer(token))
            { context.Response.StatusCode = 403; body = JsonSerializer.SerializeToUtf8Bytes(new { error = "请先登录工程师账号。" }); }
            else try
            {
                var input = await JsonSerializer.DeserializeAsync<SensorDeleteRequest>(context.Request.InputStream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new ArgumentException("请求无效。");
                sensorConfiguration.Delete(input.Channel, () => RequireEngineer(token));
                body = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, channel = input.Channel });
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or JsonException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            { context.Response.StatusCode = 400; body = JsonSerializer.SerializeToUtf8Bytes(new { error = error is ArgumentException or InvalidOperationException ? error.Message : "删除失败，请检查存储状态。" }); }
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else if (path is "/api/v1/sensors" or "/api/v1/sensors/read" && context.Request.HttpMethod == "POST")
        {
            if (!localOrigin || context.Request.ContentLength64 is < 1 or > 4096 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json")
            { context.Response.StatusCode = 403; body = []; }
            else if (!login.IsEngineer(token))
            { context.Response.StatusCode = 403; body = JsonSerializer.SerializeToUtf8Bytes(new { error = "请先登录工程师账号。" }); }
            else
            {
                try
                {
                    var input = await JsonSerializer.DeserializeAsync<SensorWrite>(context.Request.InputStream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new ArgumentException("请求无效。");
                    body = path == "/api/v1/sensors/read"
                        ? JsonSerializer.SerializeToUtf8Bytes(await sensorConfiguration.ReadAsync(input.Channel, () => RequireEngineer(token)), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })
                        : JsonSerializer.SerializeToUtf8Bytes(await sensorConfiguration.SaveAsync(input, () => RequireEngineer(token)));
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or JsonException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                { context.Response.StatusCode = 400; body = JsonSerializer.SerializeToUtf8Bytes(new { error = error is ArgumentException or InvalidOperationException ? error.Message : error is JsonException ? "请完整填写数值参数，并检查数字格式。" : "保存失败，请检查配置、权限与存储状态。" }); }
            }
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else { return null; }
        return body;
    }
}
