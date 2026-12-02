using Nl.Torque.Acquisition;
using System.Net;
using System.Text.Json;
using Nl.Torque.Services;
using Nl.Torque.Models;
using Nl.Torque.History;
using Nl.Torque.Sensors;

internal sealed partial class ApiRouter
{
    private async ValueTask<byte[]?> HandleAcquisitionAsync(HttpListenerContext context, string? path, string? token, bool localOrigin)
    {
        byte[] body;
        if (path == "/api/v1/acquisition/diagnostics" && context.Request.HttpMethod == "GET")
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            return JsonSerializer.SerializeToUtf8Bytes(acquisition.Diagnostics, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        }
        if ((path is "/api/v1/acquisition/diagnostics/refresh" or "/api/v1/acquisition/enter-op" or "/api/v1/acquisition/return-preop" or "/api/v1/acquisition/reconnect") && context.Request.HttpMethod == "POST")
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            if (!localOrigin || !login.IsEngineer(token)) { context.Response.StatusCode = 403; return JsonSerializer.SerializeToUtf8Bytes(new { error = "请先登录工程师账号。" }); }
            if (context.Request.ContentLength64 is < 1 or > 1024 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json")
            { context.Response.StatusCode = 400; return JsonSerializer.SerializeToUtf8Bytes(new { error = "请求无效。" }); }
            try
            {
                using var input = await JsonDocument.ParseAsync(context.Request.InputStream);
                if (torqueTests.Busy || inspection.Status.Running || inspection.Status.Phase is "saving" or "save-failed" || calibrationWorkflow.Busy)
                    throw new InvalidOperationException("请先结束当前测量、点检或标定操作。");
                if (!path.EndsWith("refresh", StringComparison.Ordinal))
                {
                    if (input.RootElement.ValueKind != JsonValueKind.Object || !input.RootElement.TryGetProperty("confirm", out var confirm) || confirm.ValueKind != JsonValueKind.True)
                        throw new ArgumentException("请明确确认状态切换。");
                    if (path.EndsWith("reconnect", StringComparison.Ordinal))
                    {
                        if (acquisition.ReadStatus().State == 1)
                            throw new InvalidOperationException("当前正在正常采集，无需重新连接。");
                        if (acquisition.IsConnecting)
                            throw new InvalidOperationException("正在连接，请等待本次检查完成。");
                        await acquisition.StopAcquisitionAsync();
                        var result = await acquisition.StartAcquisitionAsync();
                        if (result != 0) throw new InvalidOperationException(acquisition.ConnectionMessage ?? $"连接检查未通过（{result}），请查看诊断后重试。");
                    }
                    else if (path.EndsWith("enter-op", StringComparison.Ordinal)) await acquisition.EnterOperationalAsync();
                    else await acquisition.RequestPreOpAsync();
                }
                else await acquisition.RefreshDiagnosticsAsync();
                return JsonSerializer.SerializeToUtf8Bytes(new { ok = true });
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or JsonException)
            { context.Response.StatusCode = error is InvalidOperationException ? 503 : 400; return JsonSerializer.SerializeToUtf8Bytes(new { error = error.Message }); }
        }
        if (context.Request.HttpMethod == "GET" && (path is "/api/v1/acquisition/status" or "/api/v1/windows/status"))
        {
            var s = acquisition.ReadStatus();
            var machineId = acquisition.MachineId;
            body = JsonSerializer.SerializeToUtf8Bytes(new {
                platform = platform.Name, source = acquisition.Source, available = acquisition.Available,
                machineId, license = installedLicense.Read(machineId, DateTimeOffset.UtcNow),
                connecting = acquisition.IsConnecting, connectionMessage = acquisition.ConnectionMessage,
                connectionError = acquisition.ConnectionError,
                state = s.State, driverError = s.DriverError, vendorError = s.VendorError,
                cycleUs = s.CycleUs, encoderReadyMask = s.AuxiliaryReadyMask,
                ft6ReadyMask = s.ReadyMask, timestampNs = s.TimestampNs,
                sampleCount = s.SampleCount, droppedSamples = s.DroppedSamplesKnown ? (ulong?)s.DroppedSamples : null,
                droppedSamplesKnown = s.DroppedSamplesKnown,
                channels = new[] { s.Fx, s.Fy, s.Fz, s.Tx, s.Ty, s.Tz }
            }, LicenseJsonOptions);
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else { return null; }
        return body;
    }
}
