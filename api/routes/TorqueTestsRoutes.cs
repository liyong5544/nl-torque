using Nl.Torque.Acquisition;
using System.Net;
using System.Text.Json;
using Nl.Torque.Services;
using Nl.Torque.Models;
using Nl.Torque.History;
using Nl.Torque.Sensors;

internal sealed partial class ApiRouter
{
    private async ValueTask<byte[]?> HandleTorqueTestsAsync(HttpListenerContext context, string? path, string? token, bool localOrigin)
    {
        byte[] body;
        if (path == "/api/v1/tests/judgement-unit" && context.Request.HttpMethod == "GET")
        {
            body = JsonSerializer.SerializeToUtf8Bytes(new { unit = testOperations.ReadJudgementUnit() });
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else if (path == "/api/v1/tests/judgement-unit" && context.Request.HttpMethod == "POST")
        {
            if (!localOrigin || context.Request.ContentLength64 is < 1 or > 4096 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json")
            { context.Response.StatusCode = 403; body = JsonSerializer.SerializeToUtf8Bytes(new { error = "请求无效。" }); }
            else try
            {
                var input = await JsonSerializer.DeserializeAsync<JudgementUnitRequest>(context.Request.InputStream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new ArgumentException("请求无效。");
                body = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, unit = testOperations.SetJudgementUnit(input.Unit) });
            }
            catch (Exception e)
            { context.Response.StatusCode = e is ArgumentException or JsonException ? 400 : 503; body = JsonSerializer.SerializeToUtf8Bytes(new { error = e is ArgumentException ? e.Message : "单位同步失败。" }); }
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else if (path == "/api/v1/tests/status" && context.Request.HttpMethod == "GET")
        {
            body=JsonSerializer.SerializeToUtf8Bytes(torqueTests.Status,new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.CamelCase});
            context.Response.ContentType="application/json; charset=utf-8";
        }
        else if (path == "/api/v1/tests/storage" && context.Request.HttpMethod == "GET")
        {
            body=JsonSerializer.SerializeToUtf8Bytes(new{isWindows=OperatingSystem.IsWindows(),directory=curveStorage.DirectoryPath,retentionDays=curveStorage.RetentionDays,productDirectory=curveStorage.ProductDirectory,inspectionDirectory=curveStorage.InspectionDirectory,archiveStatus=dailyArchive.Status});context.Response.ContentType="application/json; charset=utf-8";
        }
        else if ((path is "/api/v1/tests/start" or "/api/v1/tests/select" or "/api/v1/tests/clear" or "/api/v1/tests/delete-current" or "/api/v1/tests/stop" or "/api/v1/tests/pause" or "/api/v1/tests/resume" or "/api/v1/tests/retry" or "/api/v1/tests/storage") && context.Request.HttpMethod == "POST")
        {
            if (!localOrigin || context.Request.ContentLength64 is < 1 or > 4096 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json")
            {context.Response.StatusCode=403;body=JsonSerializer.SerializeToUtf8Bytes(new{error="请求无效。"});}
            else try
            {
                if(path.EndsWith("/storage"))
                {
                    if(!login.IsEngineer(token))throw new UnauthorizedAccessException("请先登录工程师账号。");
                    var input=await JsonSerializer.DeserializeAsync<CurveDirectoryRequest>(context.Request.InputStream,new JsonSerializerOptions{PropertyNameCaseInsensitive=true})??throw new ArgumentException("请求无效。");
                    storageSettings.Save(input, () => RequireEngineer(token));
                }
                else if(path.EndsWith("/start")||path.EndsWith("/select")||path.EndsWith("/delete-current"))
                {
                    testOperations.EnsureTorqueAllowed();
                    var input=await JsonSerializer.DeserializeAsync<TestStartRequest>(context.Request.InputStream,new JsonSerializerOptions{PropertyNameCaseInsensitive=true})??throw new ArgumentException("请求无效。");
                    await testOperations.TorqueAsync(path.Split('/').Last(), input.Id, input.Mode, input.MeasurementMode, input.RecordId, () => RequireEngineer(token), input.Unit);
                }
                else torqueTests.Command(path.Split('/').Last());
                body=JsonSerializer.SerializeToUtf8Bytes(new{ok=true,directory=curveStorage.DirectoryPath});
            }
            catch(Exception e)
            {context.Response.StatusCode=e is UnauthorizedAccessException?403:e is ArgumentException?400:503;body=JsonSerializer.SerializeToUtf8Bytes(new{error=e is ArgumentException or InvalidOperationException or UnauthorizedAccessException?e.Message:e is DllNotFoundException or BadImageFormatException?"采集驱动缺失或版本不匹配。":"测试操作失败，请检查采集设备、文件夹权限和本机服务日志。"});Console.Error.WriteLine(e);}
            context.Response.ContentType="application/json; charset=utf-8";
        }
        else { return null; }
        return body;
    }
}
