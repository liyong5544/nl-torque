using Nl.Torque.Acquisition;
using System.Net;
using System.Text.Json;
using Nl.Torque.Services;
using Nl.Torque.Models;
using Nl.Torque.History;
using Nl.Torque.Sensors;

internal sealed partial class ApiRouter
{
    private ValueTask<byte[]?> HandleCatalogReadAsync(HttpListenerContext context, string? path, string? token, bool localOrigin)
    {
        byte[] body;
        if (context.Request.HttpMethod == "GET" && (path is "/api/v1/sensors" or "/api/v1/tools" or "/api/v1/tool-types" or "/api/v1/production-lines" or "/api/v1/history"))
        {
            try
            {
                store.Initialize();
                object data = path switch
                {
                    "/api/v1/sensors" => store.LoadSensors().Select(x => new { channel = x.Channel, range = Math.Max(Math.Abs(x.RangeMinimum), Math.Abs(x.RangeMaximum)), sensitivity = x.RatedOutput, accuracy = x.AccuracyPercent, identifier = x.SerialNumber, filter = x.FilterWindowSize, calibrationDate = x.CalibrationDate, validUntil = x.CalibrationValidUntil, calibrationMethod = x.CalibrationMethod, slope = x.CalibrationSlope, zero = x.ZeroRawOffset, offset = x.CalibrationOffset, zeroDate = x.ZeroDriftDate }).ToArray(),
                    "/api/v1/production-lines" => store.LoadProductionLines(),
                    "/api/v1/tools" => toolConfiguration.List(context.Request.QueryString["category"]),
                    "/api/v1/tool-types" => store.LoadToolTypes().Where(x => x.Name != ToolRecord.PulseToolType).Select(x => new { name = x.Name, imageFile = x.ImageFile, toolCount = x.ToolCount }).ToArray(),
                    _ => store.QueryHistory(limit: 100, category: "torque").Select(x => new { id = x.Id, time = x.StartedAt, tool = x.ToolName, serial = x.SerialNumber, mode = x.TestMode, value = x.ResultValue, target = x.ReportTargetValue, lower = x.ReportLowerLimit, upper = x.ReportUpperLimit, result = x.DisplayResult }).ToArray()
                };
                body = JsonSerializer.SerializeToUtf8Bytes(data);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("存储读取失败：" + error.Message);
                context.Response.StatusCode = error is ArgumentException ? 400 : 503;
                body = JsonSerializer.SerializeToUtf8Bytes(new { error = error is ArgumentException ? error.Message : "存储不可用" });
            }
            context.Response.ContentType = "application/json; charset=utf-8";
        }
        else { return ValueTask.FromResult<byte[]?>(null); }
        return ValueTask.FromResult<byte[]?>(body);
    }
}
