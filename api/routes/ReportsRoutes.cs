using Nl.Torque.Acquisition;
using System.Net;
using System.Text.Json;
using Nl.Torque.Services;
using Nl.Torque.Models;
using Nl.Torque.History;
using Nl.Torque.Sensors;

internal sealed partial class ApiRouter
{
    private async ValueTask<byte[]?> HandleReportsAsync(HttpListenerContext context, string? path, string? token, bool localOrigin)
    {
        byte[] body;
        if (path == "/api/v1/reports/preview" && context.Request.HttpMethod == "POST")
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            if (!localOrigin || context.Request.ContentLength64 is < 1 or > 262144 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json")
            { context.Response.StatusCode = 403; body = JsonSerializer.SerializeToUtf8Bytes(new { error = "请求无效。" }); }
            else try
            {
                var request = await JsonSerializer.DeserializeAsync<PdfReportRequest>(context.Request.InputStream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new ArgumentException("报告请求无效。");
                body = JsonSerializer.SerializeToUtf8Bytes(reportExport.Preview(request), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            }
            catch (Exception error)
            { Console.Error.WriteLine(error); context.Response.StatusCode = error is ArgumentException or JsonException ? 400 : 503; body = JsonSerializer.SerializeToUtf8Bytes(new { error = error is ArgumentException ? error.Message : "报告数据读取失败。" }); }
        }
        else if (path == "/api/v1/reports/save-pdf" && context.Request.HttpMethod == "POST")
        {
            context.Response.ContentType="application/json; charset=utf-8";
            if(!localOrigin || context.Request.ContentLength64 is < 1 or > 8000000 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json")
            {context.Response.StatusCode=403;body=JsonSerializer.SerializeToUtf8Bytes(new{error="请求无效。"});}
            else try
            {
                var request=await JsonSerializer.DeserializeAsync<PdfReportRequest>(context.Request.InputStream,new JsonSerializerOptions{PropertyNameCaseInsensitive=true})??throw new ArgumentException("报告内容无效。");
                var saved=await reportExport.SavePdfAsync(request);body=JsonSerializer.SerializeToUtf8Bytes(new{path=saved});
            }catch(Exception error){Console.Error.WriteLine(error);context.Response.StatusCode=500;body=JsonSerializer.SerializeToUtf8Bytes(new{error=error is InvalidOperationException or ArgumentException?error.Message:"PDF 保存失败，请检查文件夹权限。"});}
        }
        else if (path == "/api/v1/reports/save-excel" && context.Request.HttpMethod == "POST")
        {
            context.Response.ContentType="application/json; charset=utf-8";
            if(!localOrigin || context.Request.ContentLength64 is < 1 or > 100_000_000 || context.Request.ContentType?.Split(';')[0].Trim() != "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")
            {context.Response.StatusCode=403;body=JsonSerializer.SerializeToUtf8Bytes(new{error="请求无效。"});}
            else try
            {
                var category=context.Request.QueryString["category"];
                var destination = await reportExport.SaveExcelAsync(category, context.Request.InputStream);
                body=JsonSerializer.SerializeToUtf8Bytes(new{path=destination});
            }catch(Exception error){context.Response.StatusCode=500;Console.Error.WriteLine(error);body=JsonSerializer.SerializeToUtf8Bytes(new{error="报告保存失败，请检查文件夹权限。"});}
        }
        else { return null; }
        return body;
    }
}
