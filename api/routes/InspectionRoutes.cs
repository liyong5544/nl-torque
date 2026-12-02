using Nl.Torque.Acquisition;
using System.Net;
using System.Text.Json;
using Nl.Torque.Services;
using Nl.Torque.Models;
using Nl.Torque.History;
using Nl.Torque.Sensors;

internal sealed partial class ApiRouter
{
    private async ValueTask<byte[]?> HandleInspectionAsync(HttpListenerContext context, string? path, string? token, bool localOrigin)
    {
        byte[] body;
        if ((path is "/api/v1/inspection/table-export" or "/api/v1/inspection/day-table") && context.Request.HttpMethod == "POST")
        {
            if (!localOrigin || context.Request.ContentLength64 is < 1 or > 5_000_000 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json")
            { context.Response.StatusCode = !localOrigin ? 403 : 400; body = []; }
            else
            {
                try
                {
                    var input = await JsonSerializer.DeserializeAsync<InspectionDayTableRequest>(context.Request.InputStream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new ArgumentException();
                    if (path.EndsWith("/day-table", StringComparison.Ordinal))
                    { body = JsonSerializer.SerializeToUtf8Bytes(inspectionResults.DayTable(input), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }); context.Response.ContentType = "application/json; charset=utf-8"; }
                    else { body = inspectionResults.ExportTable(input); context.Response.ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"; }
                }
                catch { context.Response.StatusCode = 400; body = []; }
            }
        }
        else if ((path is "/api/v1/inspection/history" or "/api/v1/inspection/selection") && context.Request.HttpMethod == "GET")
        {
            try
            {
                var q = context.Request.QueryString;
                DateTimeOffset? Date(string? value, bool end)
                {
                    if (string.IsNullOrEmpty(value)) return null;
                    if (!DateTime.TryParseExact(value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var parsed)) throw new ArgumentException("日期无效。");
                    return new DateTimeOffset(end ? parsed.AddDays(1) : parsed, BeijingClock.Offset);
                }
                if (!int.TryParse(q["offset"] ?? "0", out var offset) || offset < 0 || !int.TryParse(q["limit"] ?? "20", out var limit) || limit is < 1 or > 100) throw new ArgumentException("分页参数无效。");
                body = JsonSerializer.SerializeToUtf8Bytes(inspectionResults.Query(Date(q["from"], false), Date(q["to"], true), q["search"] ?? "", q["type"] ?? "", q["line"] ?? "", offset, limit, path.EndsWith("/selection", StringComparison.Ordinal)));
            }
            catch (Exception error)
            {
                context.Response.StatusCode = error is ArgumentException ? 400 : 503;
                body = JsonSerializer.SerializeToUtf8Bytes(new { error = error is ArgumentException ? error.Message : "点检记录不可用。" });
            }
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else if (path == "/api/v1/inspection/curves" && context.Request.HttpMethod == "GET")
        {
            try
            {
                if (!long.TryParse(context.Request.QueryString["id"], out var id) || id <= 0) throw new ArgumentException("记录编号无效。");
                body = JsonSerializer.SerializeToUtf8Bytes(inspectionResults.Curves(id));
            }
            catch (Exception error)
            {
                context.Response.StatusCode = error is ArgumentException ? 400 : 503;
                body = JsonSerializer.SerializeToUtf8Bytes(new { error = error is ArgumentException ? error.Message : "点检曲线不可用。" });
            }
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else if (path == "/api/v1/inspection/result" && context.Request.HttpMethod == "GET")
        {
            try
            {
                if (!long.TryParse(context.Request.QueryString["toolId"], out var toolId) || toolId <= 0) throw new ArgumentException("工具编号无效。");
                var q = context.Request.QueryString;
                if (!int.TryParse(q["afterAttempt"] ?? "0", out var afterAttempt) || afterAttempt < 0) throw new ArgumentException("曲线游标无效。");
                body = JsonSerializer.SerializeToUtf8Bytes(inspectionResults.Result(toolId, q["runId"], afterAttempt, q["includeAttempts"] != "false"));
            }
            catch (Exception error)
            {
                context.Response.StatusCode = error is ArgumentException ? 400 : 503;
                body = JsonSerializer.SerializeToUtf8Bytes(new { error = "点检结果暂不可用。" });
            }
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else if (path == "/api/v1/inspection/capabilities" && context.Request.HttpMethod == "GET")
        {
            body = JsonSerializer.SerializeToUtf8Bytes(new { configuration = true, acquisition = inspection.Available });
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else if (path == "/api/v1/inspection/export" && context.Request.HttpMethod == "GET")
        {
            try
            {
                body = inspectionResults.ExportDay(BeijingClock.Today);
                context.Response.ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
                context.Response.Headers.Add("Content-Disposition", "attachment; filename=daily-inspection.xlsx");
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error.Message);
                context.Response.StatusCode = 503;
                body = JsonSerializer.SerializeToUtf8Bytes(new { error = "点检情况导出失败，请检查存储状态。" });
                context.Response.ContentType = "application/json; charset=utf-8";
            }
        }
        else if ((path is "/api/v1/inspection/start" or "/api/v1/inspection/stop" or "/api/v1/inspection/retry") && context.Request.HttpMethod == "POST")
        {
            if (!localOrigin || context.Request.ContentLength64 is < 1 or > 4096 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json")
            { context.Response.StatusCode = 403; body = JsonSerializer.SerializeToUtf8Bytes(new { error = "请求无效。" }); }
            else try
            {
                var input = await JsonSerializer.DeserializeAsync<InspectionStartRequest>(context.Request.InputStream, new JsonSerializerOptions { PropertyNameCaseInsensitive=true }) ?? throw new ArgumentException("请求无效。");
                if (path.EndsWith("/start")) await testOperations.StartInspectionAsync(input.Id, input.Unit);
                else if (path.EndsWith("/stop")) inspection.Stop();
                else inspection.RetrySave();
                body = JsonSerializer.SerializeToUtf8Bytes(new { started = inspection.Status.Running, status = inspection.Status });
            }
            catch (Exception e)
            { context.Response.StatusCode = e is ArgumentException ? 400 : 503; body = JsonSerializer.SerializeToUtf8Bytes(new { error = e is ArgumentException or InvalidOperationException ? e.Message : e is DllNotFoundException or BadImageFormatException ? "采集驱动缺失或版本不匹配，请检查采集驱动安装。" : "点检启动或保存失败，请检查EtherCAT与本机服务日志。" }); Console.Error.WriteLine(e); }
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else if (path == "/api/v1/inspection/line-export" && context.Request.HttpMethod == "GET")
        {
            try
            {
                var raw = context.Request.QueryString["date"];
                var date = string.IsNullOrEmpty(raw) ? BeijingClock.Today : DateTime.ParseExact(raw, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                body = inspectionResults.ExportLine(date);
                context.Response.ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
            }
            catch (Exception error) { context.Response.StatusCode = error is ArgumentException or FormatException ? 400 : 503; body = JsonSerializer.SerializeToUtf8Bytes(new { error = "产线点检导出失败。" }); context.Response.ContentType = "application/json; charset=utf-8"; }
        }
        else { return null; }
        return body;
    }
}
