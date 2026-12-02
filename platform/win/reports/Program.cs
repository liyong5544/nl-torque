using System.Text.Json;
using Nl.Torque.Models;
using Nl.Torque.Services;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        try
        {
            var request=JsonSerializer.Deserialize<ReportRequest>(Console.In.ReadToEnd(),new JsonSerializerOptions{PropertyNameCaseInsensitive=true}) ?? throw new ArgumentException("报告请求无效。");
            TorqueUnits.UseKgfCentimetres=request.Unit=="kgf·cm";
            PdfReportService.Create(request.Path,request.Tool,request.Sensor,request.Records);
            Console.WriteLine("OK");return 0;
        }
        catch(Exception error){Console.Error.WriteLine(error.Message);return 1;}
    }
}
internal sealed class ReportRequest
{
    public string Path {get;set;}="";
    public string Unit {get;set;}="N·m";
    public ToolRecord Tool {get;set;}=new();
    public TorqueSensorProfile? Sensor {get;set;}
    public List<TestRecord> Records {get;set;}=[];
}
