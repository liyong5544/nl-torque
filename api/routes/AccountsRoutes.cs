using Nl.Torque.Acquisition;
using System.Net;
using System.Text.Json;
using Nl.Torque.Services;
using Nl.Torque.Models;
using Nl.Torque.History;
using Nl.Torque.Sensors;

internal sealed partial class ApiRouter
{
    private async ValueTask<byte[]?> HandleAccountsAsync(HttpListenerContext context, string? path, string? token, bool localOrigin)
    {
        byte[] body;
        if (path == "/api/v1/users/manage" && context.Request.HttpMethod == "POST")
        {
            context.Response.ContentType="application/json; charset=utf-8";
            if(!localOrigin || !login.IsEngineer(token) || context.Request.ContentLength64 is < 1 or > 4096 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json") { context.Response.StatusCode=403; body=JsonSerializer.SerializeToUtf8Bytes(new { error="请先登录工程师账号。" }); }
            else try { using var doc=await JsonDocument.ParseAsync(context.Request.InputStream); var root=doc.RootElement; string Read(string key)=>root.TryGetProperty(key,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString()??"":""; var action=Read("action"); if(action=="list") body=JsonSerializer.SerializeToUtf8Bytes(login.ListUsers(token,Read("adminPassword"))); else { if(action is not ("edit" or "delete") || !Guid.TryParse(Read("id"),out var id)) throw new ArgumentException("请求无效。"); login.ManageUser(token,Read("adminPassword"),id,Read("name"),Read("role"),Read("password"),action=="delete"); body=JsonSerializer.SerializeToUtf8Bytes(new { ok=true }); } }
            catch(Exception e) { context.Response.StatusCode=400; body=JsonSerializer.SerializeToUtf8Bytes(new { error=e.Message }); }
        }
        else if ((path is "/api/v1/users" or "/api/v1/password") && context.Request.HttpMethod == "POST")
        {
            if (!localOrigin || context.Request.ContentLength64 is < 1 or > 4096 || context.Request.ContentType?.Split(';')[0].Trim() != "application/json")
            { context.Response.StatusCode = 403; body = []; }
            else
            {
                try
                {
                    using var doc = await JsonDocument.ParseAsync(context.Request.InputStream);
                    string Read(string key) => doc.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
                    if (path == "/api/v1/users") login.Create(token, Read("name"), Read("password"), Read("role"), Read("adminPassword"));
                    else { login.ChangePassword(token, Read("oldPassword"), Read("newPassword")); context.Response.Headers.Add("Set-Cookie", "nl_session=; Path=/; HttpOnly; SameSite=Strict; Max-Age=0"); }
                    body = JsonSerializer.SerializeToUtf8Bytes(new { ok = true });
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or ArgumentException or JsonException or IOException)
                { context.Response.StatusCode = 400; body = JsonSerializer.SerializeToUtf8Bytes(new { error = ex is JsonException or IOException ? "账号操作失败，请检查账号目录。" : ex.Message }); }
            }
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else if (path == "/api/v1/session" && context.Request.HttpMethod == "POST")
        {
            if (!localOrigin || context.Request.ContentLength64 is < 1 or > 4096 ||
                context.Request.ContentType?.Split(';')[0].Trim() != "application/json")
            { context.Response.StatusCode = 403; body = []; }
            else
            {
                try
                {
                    using var doc = await JsonDocument.ParseAsync(context.Request.InputStream);
                    string name = doc.RootElement.GetProperty("name").GetString() ?? "";
                    string password = doc.RootElement.GetProperty("password").GetString() ?? "";
                    var user = login.Authenticate(name, password, out var newToken);
                    context.Response.Headers.Add("Set-Cookie", $"nl_session={newToken}; Path=/; HttpOnly; SameSite=Strict; Max-Age=28800");
                    body = JsonSerializer.SerializeToUtf8Bytes(user);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or JsonException or KeyNotFoundException)
                { context.Response.StatusCode = 401; body = JsonSerializer.SerializeToUtf8Bytes(new { error = ex is JsonException or KeyNotFoundException ? "请求无效" : ex.Message }); }
            }
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else if (path == "/api/v1/session" && context.Request.HttpMethod == "DELETE")
        {
            if (!localOrigin) { context.Response.StatusCode = 403; body = []; }
            else { login.Logout(token); context.Response.Headers.Add("Set-Cookie", "nl_session=; Path=/; HttpOnly; SameSite=Strict; Max-Age=0"); body = []; }
        }
        else if (path == "/api/v1/session" && context.Request.HttpMethod == "GET")
        {
            body = JsonSerializer.SerializeToUtf8Bytes(login.Current(token));
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else { return null; }
        return body;
    }
}
