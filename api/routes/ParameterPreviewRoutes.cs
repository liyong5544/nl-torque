using System.Net;
using System.Text.Json;

internal sealed partial class ApiRouter
{
    private async ValueTask<byte[]?> HandleParameterPreviewAsync(HttpListenerContext context, string? path, string? token, bool localOrigin)
    {
        if (path != "/api/v1/tools/preview-limits" || context.Request.HttpMethod != "POST") return null;
        context.Response.ContentType = "application/json; charset=utf-8";
        if (!localOrigin || context.Request.ContentLength64 is < 1 or > 4096 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json")
        { context.Response.StatusCode = 403; return JsonSerializer.SerializeToUtf8Bytes(new { error = "请求无效。" }); }
        try
        {
            var input = await JsonSerializer.DeserializeAsync<LimitPreviewRequest>(context.Request.InputStream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new ArgumentException("请输入目标值和扭矩上下限比例。");
            var result = ToolConfigurationWorkflow.Preview(input);
            return JsonSerializer.SerializeToUtf8Bytes(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        }
        catch (Exception error) when (error is ArgumentException or JsonException)
        { context.Response.StatusCode = 400; return JsonSerializer.SerializeToUtf8Bytes(new { error = error is ArgumentException ? error.Message : "请输入有效的目标值和扭矩上下限比例。" }); }
    }
}
