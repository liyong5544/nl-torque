using Nl.Torque.Acquisition;
using System.Net;
using System.Text.Json;
using Nl.Torque.Services;
using Nl.Torque.Models;
using Nl.Torque.History;
using Nl.Torque.Sensors;

internal sealed partial class ApiRouter
{
    private async ValueTask<byte[]?> HandleCalibrationAsync(HttpListenerContext context, string? path, string? token, bool localOrigin)
    {
        byte[] body;
        if ((path is "/api/v1/calibration/configure" or "/api/v1/calibration/calculate" or "/api/v1/calibration/save" or "/api/v1/calibration/reset" or "/api/v1/calibration/zero" or "/api/v1/calibration/prepare" or "/api/v1/calibration/clear") && context.Request.HttpMethod == "POST")
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            if (!localOrigin) { context.Response.StatusCode = 403; return JsonSerializer.SerializeToUtf8Bytes(new { error = "请求来源无效。" }); }
            if (!login.IsEngineer(token)) { context.Response.StatusCode = 403; return JsonSerializer.SerializeToUtf8Bytes(new { error = "请先登录工程师账号。" }); }
            if (context.Request.ContentLength64 is < 1 or > 16384 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json")
            { context.Response.StatusCode = 400; return JsonSerializer.SerializeToUtf8Bytes(new { error = "请求无效。" }); }
            try
            {
                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                object result;
                if (path.EndsWith("/zero", StringComparison.Ordinal))
                    result = await calibrationWorkflow.ApplyZeroAsync(await JsonSerializer.DeserializeAsync<CalibrationCaptureRequest>(context.Request.InputStream, options) ?? throw new ArgumentException("零点无效。"), () => RequireEngineer(token));
                else if (path.EndsWith("/calculate", StringComparison.Ordinal))
                    result = await calibrationWorkflow.CalculateAsync(await JsonSerializer.DeserializeAsync<CalibrationCalculateRequest>(context.Request.InputStream, options) ?? throw new ArgumentException("标定点无效。"), () => RequireEngineer(token));
                else if (path.EndsWith("/save", StringComparison.Ordinal))
                    result = await calibrationWorkflow.SaveAsync(await JsonSerializer.DeserializeAsync<CalibrationSaveRequest>(context.Request.InputStream, options) ?? throw new ArgumentException("标定计算无效。"), () => RequireEngineer(token));
                else
                {
                    var input = await JsonSerializer.DeserializeAsync<CalibrationChannelRequest>(context.Request.InputStream, options) ?? throw new ArgumentException("通道无效。");
                    if (path.EndsWith("/prepare", StringComparison.Ordinal)) result = await calibrationWorkflow.PrepareAsync(input.Channel, () => RequireEngineer(token));
                    else if (path.EndsWith("/clear", StringComparison.Ordinal)) result = calibrationWorkflow.ClearParameters(input.Channel, () => RequireEngineer(token));
                    else if (path.EndsWith("/configure", StringComparison.Ordinal)) result = await calibrationWorkflow.ConfigureAsync(input.Channel, () => RequireEngineer(token));
                    else { calibrationWorkflow.Reset(input.Channel, () => RequireEngineer(token)); result = new { reset = true }; }
                }
                body = JsonSerializer.SerializeToUtf8Bytes(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                context.Response.StatusCode = error is UnauthorizedAccessException ? 403 : error is ArgumentException or JsonException ? 400 : 503;
                body = JsonSerializer.SerializeToUtf8Bytes(new { error = error is ArgumentException or InvalidOperationException or UnauthorizedAccessException ? error.Message : error is JsonException ? "请输入有效的标定参数。" : "标定操作失败，请检查采集设备和存储状态。" });
            }
        }
        else if ((path is "/api/v1/calibration/capture" or "/api/v1/calibration/capture-point") && context.Request.HttpMethod == "POST")
        {
            if (!localOrigin || !login.IsEngineer(token)) { context.Response.StatusCode = 403; body = JsonSerializer.SerializeToUtf8Bytes(new { error = "请先登录工程师账号。" }); }
            else if (context.Request.ContentLength64 is < 1 or > 4096 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json") { context.Response.StatusCode = 400; body = JsonSerializer.SerializeToUtf8Bytes(new { error = "请求无效。" }); }
            else try
            {
                var input = await JsonSerializer.DeserializeAsync<CalibrationCaptureRequest>(context.Request.InputStream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new ArgumentException("请求无效。");
                var id = path == "/api/v1/calibration/capture-point"
                    ? await calibrationWorkflow.StartPointAsync(input, () => RequireEngineer(token))
                    : calibrationWorkflow.StartRaw(input, () => RequireEngineer(token));
                body = JsonSerializer.SerializeToUtf8Bytes(new { id });
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or JsonException or IOException or Microsoft.Data.Sqlite.SqliteException)
            { context.Response.StatusCode = 400; body = JsonSerializer.SerializeToUtf8Bytes(new { error = error is ArgumentException or InvalidOperationException ? error.Message : "采集失败。" }); }
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else if (path == "/api/v1/calibration/capture" && context.Request.HttpMethod == "GET")
        {
            try
            {
                if (!login.IsEngineer(token)) throw new UnauthorizedAccessException();
                if (!long.TryParse(context.Request.QueryString["id"], out var id) || id <= 0) throw new ArgumentException("采集任务无效。");
                body = JsonSerializer.SerializeToUtf8Bytes(calibrationCapture.Status(id));
            }
            catch (Exception error) when (error is ArgumentException or UnauthorizedAccessException)
            { context.Response.StatusCode = error is UnauthorizedAccessException ? 403 : 400; body = JsonSerializer.SerializeToUtf8Bytes(new { error = error is UnauthorizedAccessException ? "请先登录工程师账号。" : error.Message }); }
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else { return null; }
        return body;
    }
}
