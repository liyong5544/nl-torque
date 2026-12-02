using Nl.Torque.Acquisition;
using System.Net;
using System.Text.Json;
using Nl.Torque.Services;
using Nl.Torque.Models;
using Nl.Torque.History;
using Nl.Torque.Sensors;

internal sealed partial class ApiRouter
{
    private async ValueTask<byte[]?> HandleStaticFilesAsync(HttpListenerContext context, string? path, string? token, bool localOrigin)
    {
        byte[] body;
        if (context.Request.HttpMethod == "GET" && (path is not null && path.StartsWith("/assets/tool-uploads/", StringComparison.Ordinal)))
        {
            var name = path["/assets/tool-uploads/".Length..];
            var file = ToolImages.PathFor(name, storePath);
            if (file is null || !File.Exists(file)) { context.Response.StatusCode = 404; body = []; }
            else { body = await File.ReadAllBytesAsync(file); context.Response.ContentType = name.EndsWith(".png", StringComparison.Ordinal) ? "image/png" : "image/jpeg"; context.Response.Headers["X-Content-Type-Options"] = "nosniff"; }
        }
        else if (context.Request.HttpMethod == "GET" && (path == "/assets/report-torque-cal.png")) { body=await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory,"web","assets","report-torque-cal.png"));context.Response.ContentType="image/png"; }
        else if (context.Request.HttpMethod == "GET" && (path is "/assets/tools/digital_wrench.png" or "/assets/tools/kata_wrench.png" or "/assets/tools/electric_wrench.png" or "/assets/tools/hydraulic_pulse_wrench.png"))
        {
            body = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "web", "assets", "tools", Path.GetFileName(path)));
            context.Response.ContentType = "image/png";
        }
        else if (context.Request.HttpMethod == "GET" && (path is "/app.js" or "/dual-axis-plot-model.js" or "/styles.css"))
        {
            body = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "web", Path.GetFileName(path)));
            context.Response.ContentType = path.EndsWith(".js", StringComparison.Ordinal)
                ? "text/javascript; charset=utf-8" : "text/css; charset=utf-8";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        }
        else if (context.Request.HttpMethod == "GET" && (path is "/" or "/index.html" or "/company-logo.ico"))
        {
            string filename = path == "/company-logo.ico" ? "company-logo.ico" : "index.html";
            body = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "web", filename));
            context.Response.ContentType = filename.EndsWith(".ico") ? "image/x-icon" : "text/html; charset=utf-8";
        }
        else { return null; }
        return body;
    }
}
