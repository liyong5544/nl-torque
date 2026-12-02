using Nl.Torque.Acquisition;
using System.Net;
using System.Text.Json;
using Nl.Torque.Services;
using Nl.Torque.Models;
using Nl.Torque.History;
using Nl.Torque.Sensors;

internal sealed partial class ApiRouter
{
    private async ValueTask<byte[]?> HandleHistoryAsync(HttpListenerContext context, string? path, string? token, bool localOrigin)
    {
        byte[] body;
        if (path == "/api/v1/history/save-png" && context.Request.HttpMethod == "POST")
            return await SaveHistoryPngAsync(context, localOrigin);

        if (path == "/api/v1/history/export-selected" && context.Request.HttpMethod == "POST")
        {
            if (!localOrigin || context.Request.ContentLength64 is < 1 or > 20000000 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json")
            { context.Response.StatusCode = 403; body = JsonSerializer.SerializeToUtf8Bytes(new { error = "请求无效。" }); context.Response.ContentType = "application/json; charset=utf-8"; }
            else try
            {
                var ids = await JsonSerializer.DeserializeAsync<long[]>(context.Request.InputStream) ?? [];
                body = history.ExportSelected(ids);
                context.Response.ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
                context.Response.Headers.Add("Content-Disposition", "attachment; filename=selected-history.xlsx");
            }
            catch (Exception error)
            {
                context.Response.StatusCode = error is ArgumentException ? 400 : 503;
                body = JsonSerializer.SerializeToUtf8Bytes(new { error = error is ArgumentException ? error.Message : "导出失败，请检查存储状态。" });
                context.Response.ContentType = "application/json; charset=utf-8";
            }
        }
        else if (path == "/api/v1/history/daily" && context.Request.HttpMethod == "GET")
        {
            try
            {
                body = inspectionResults.ExportDay(BeijingClock.Today);
                context.Response.ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
                context.Response.Headers.Add("Content-Disposition", "attachment; filename=daily-inspection.xlsx");
            }
            catch (Exception error) { Console.Error.WriteLine(error.Message); context.Response.StatusCode = 503; body = JsonSerializer.SerializeToUtf8Bytes(new { error = "当日点检导出失败。" }); context.Response.ContentType = "application/json; charset=utf-8"; }
        }
        else if (path == "/api/v1/history/samples" && context.Request.HttpMethod == "GET")
        {
            try
            {
                if (!long.TryParse(context.Request.QueryString["id"], out var id) || id <= 0) throw new ArgumentException("记录编号无效。");
                body = JsonSerializer.SerializeToUtf8Bytes(history.Curve(id));
            }
            catch (Exception error) { context.Response.StatusCode = error is ArgumentException ? 400 : 503; body = JsonSerializer.SerializeToUtf8Bytes(new { error = error is ArgumentException ? error.Message : "波形读取失败。" }); }
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else if (path == "/api/v1/history/delete" && context.Request.HttpMethod == "POST")
        {
            if (!localOrigin || !login.IsEngineer(token)) { context.Response.StatusCode = 403; body = JsonSerializer.SerializeToUtf8Bytes(new { error = "请先登录工程师账号。" }); }
            else if (context.Request.ContentLength64 is < 1 or > 262144 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json") { context.Response.StatusCode = 400; body = []; }
            else try
            {
                var ids = await JsonSerializer.DeserializeAsync<long[]>(context.Request.InputStream) ?? [];
                var deleted = history.Delete(ids, () => { if (!login.IsEngineer(token)) throw new UnauthorizedAccessException(); });
                body = JsonSerializer.SerializeToUtf8Bytes(new { deleted });
            }
            catch (Exception error) { context.Response.StatusCode = 400; body = JsonSerializer.SerializeToUtf8Bytes(new { error = error is ArgumentException ? error.Message : "删除未全部完成，请刷新记录并核对。" }); }
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else if ((path is "/api/v1/history/query" or "/api/v1/history/export" or "/api/v1/history/selection") && context.Request.HttpMethod == "GET")
        {
            try
            {
                var query = context.Request.QueryString;
                var search = query["search"]?.Trim() ?? "";
                var result = query["result"] ?? "";
                var type = query["type"]?.Trim() ?? "";
                if (type.Length > 128) throw new ArgumentException("工具类型无效。");
                if (search.Length > 128 || (result != "" && result != "合格" && result != "不合格" && result != "未设限")) throw new ArgumentException("筛选条件无效。");
                DateTimeOffset? Date(string? value, bool end)
                {
                    if (string.IsNullOrEmpty(value)) return null;
                    if (!DateTime.TryParseExact(value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var parsed)) throw new ArgumentException("日期无效。");
                    return new DateTimeOffset(end ? parsed.AddDays(1) : parsed, TimeSpan.FromHours(8));
                }
                var from = Date(query["from"], false); var before = Date(query["to"], true);
                if (from.HasValue && before.HasValue && from >= before) throw new ArgumentException("日期范围无效。");
                var filter = new HistoryFilter(search, result, type, from, before, query["category"] ?? "");
                if (path.EndsWith("/export", StringComparison.Ordinal))
                {
                    if (query["template"] == "1") body = history.ExportTemplate(filter.Category);
                    else body = history.ExportFiltered(filter);
                    context.Response.ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
                    context.Response.Headers.Add("Content-Disposition", "attachment; filename=history.xlsx");
                }
                else if (path.EndsWith("/selection", StringComparison.Ordinal))
                {
                    body = JsonSerializer.SerializeToUtf8Bytes(history.QueryResponse(filter, 0, 1048575, true));
                    context.Response.ContentType = "application/json; charset=utf-8";
                }
                else
                {
                    var offset = int.TryParse(query["offset"], out var o) ? Math.Clamp(o, 0, 1000000) : 0;
                    var limit = int.TryParse(query["limit"], out var l) && (l == 20 || l == 50 || l == 100) ? l : 20;
                    body = JsonSerializer.SerializeToUtf8Bytes(history.QueryResponse(filter, offset, limit, false));
                    context.Response.ContentType = "application/json; charset=utf-8";
                }
            }
            catch (Exception error)
            {
                context.Response.StatusCode = error is ArgumentException or InvalidOperationException ? 400 : 503;
                body = JsonSerializer.SerializeToUtf8Bytes(new { error = error is ArgumentException or InvalidOperationException ? error.Message : "历史记录不可用。" });
                context.Response.ContentType = "application/json; charset=utf-8";
            }
        }
        else if (path is "/api/v1/history/curves" or "/api/v1/history/statistics" && context.Request.HttpMethod == "POST")
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            if (!localOrigin || context.Request.ContentLength64 is < 1 or > 262144 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json")
            { context.Response.StatusCode = 403; body = JsonSerializer.SerializeToUtf8Bytes(new { error = "请求无效。" }); }
            else try
            {
                var ids = await JsonSerializer.DeserializeAsync<long[]>(context.Request.InputStream) ?? [];
                body = JsonSerializer.SerializeToUtf8Bytes(path.EndsWith("/curves") ? history.Curves(ids) : history.Statistics(ids));
            }
            catch (Exception error) { context.Response.StatusCode = error is ArgumentException ? 400 : 503; body = JsonSerializer.SerializeToUtf8Bytes(new { error = error is ArgumentException ? error.Message : "结果分析失败。" }); }
        }
        else { return null; }
        return body;
    }

    private async Task<byte[]> SaveHistoryPngAsync(HttpListenerContext context, bool localOrigin)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        if (!localOrigin)
        {
            context.Response.StatusCode = 403;
            return JsonSerializer.SerializeToUtf8Bytes(new { error = "请求无效。" });
        }

        var request = context.Request;
        if (request.ContentType?.Split(';')[0].Trim() != "image/png")
        {
            context.Response.StatusCode = 400;
            return JsonSerializer.SerializeToUtf8Bytes(new { error = "请选择 PNG 图片。" });
        }

        try
        {
            var path = await store.SaveCurvePngAsync(request.InputStream, request.ContentLength64);
            return JsonSerializer.SerializeToUtf8Bytes(new { path });
        }
        catch (ArgumentException error)
        {
            context.Response.StatusCode = 400;
            return JsonSerializer.SerializeToUtf8Bytes(new { error = error.Message });
        }
        catch (EndOfStreamException)
        {
            context.Response.StatusCode = 400;
            return JsonSerializer.SerializeToUtf8Bytes(new { error = "PNG 图片数据不完整。" });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        {
            Console.Error.WriteLine(error.Message);
            context.Response.StatusCode = 503;
            return JsonSerializer.SerializeToUtf8Bytes(new { error = "PNG 保存失败，请检查存储目录。" });
        }
    }
}
