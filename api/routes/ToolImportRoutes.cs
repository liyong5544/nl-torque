using Nl.Torque.Acquisition;
using System.Net;
using System.Text.Json;
using Nl.Torque.Services;
using Nl.Torque.Models;
using Nl.Torque.History;
using Nl.Torque.Sensors;

internal sealed partial class ApiRouter
{
    private async ValueTask<byte[]?> HandleToolImportAsync(HttpListenerContext context, string? path, string? token, bool localOrigin)
    {
        byte[] body;
        if ((path is "/api/v1/tools/import/preview" or "/api/v1/tools/import/commit") && context.Request.HttpMethod == "POST")
        {
            if (!localOrigin || context.Request.ContentLength64 is < 1 or > 7340032 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json")
            { context.Response.StatusCode = 403; body = []; }
            else if (!login.IsEngineer(token))
            { context.Response.StatusCode = 403; body = JsonSerializer.SerializeToUtf8Bytes(new { error = "请先登录工程师账号。" }); }
            else
            {
                try
                {
                    var request = await JsonSerializer.DeserializeAsync<ImportRequest>(context.Request.InputStream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new ArgumentException("请求无效。");
                    if (path.EndsWith("/commit", StringComparison.Ordinal))
                        body = JsonSerializer.SerializeToUtf8Bytes(new { imported = toolImport.Commit(request, () => RequireEngineer(token)) });
                    else
                    {
                        var rows = toolImport.Preview(request, () => RequireEngineer(token));
                        body = JsonSerializer.SerializeToUtf8Bytes(rows.Select(r => new { row = r.ExcelRow, name = r.Name, serial = r.SerialNumber, action = r.Action, message = r.Message, valid = r.IsValid, include = r.Include }).ToArray());
                    }
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or JsonException or FormatException or Microsoft.Data.Sqlite.SqliteException)
                { context.Response.StatusCode = 400; body = JsonSerializer.SerializeToUtf8Bytes(new { error = error is ArgumentException or InvalidOperationException ? error.Message : "导入失败，请检查文件和数据。" }); }
            }
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else if (path == "/api/v1/tools/export" && context.Request.HttpMethod == "GET")
        {
            if (!login.IsEngineer(token)) { context.Response.StatusCode = 403; body = []; }
            else
            {
                try { store.Initialize(); body = ToolExcelBridge.Export(store, context.Request.QueryString["category"], context.Request.QueryString["template"] == "1"); context.Response.ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"; context.Response.Headers.Add("Content-Disposition", "attachment; filename=tools.xlsx"); }
                catch (Exception error) { Console.Error.WriteLine(error.Message); context.Response.StatusCode = 500; body = []; }
            }
        }
        else { return null; }
        return body;
    }
}
