using Nl.Torque.Acquisition;
using Nl.Torque.Licensing;
using System.Net;
using System.Text.Json;
using Nl.Torque.Services;
using Nl.Torque.Models;
using Nl.Torque.History;
using Nl.Torque.Sensors;

public static class BackendHost
{
    private const string DefaultPort = "18766";
    public const string LoopbackOrigin = $"http://127.0.0.1:{DefaultPort}";
    internal const string LocalhostOrigin = $"http://localhost:{DefaultPort}";
    public const string DefaultAddress = LoopbackOrigin + "/";
public static async Task RunAsync(IPlatformServices platform, Action? onReady = null)
{
// Windows keeps a diagnostic session first; sampling begins only after an explicit OP request.

var reportWriter = platform.CreateReportWriter();
var login = new LoginService();
// Separate v3 storage; configuration writes remain disabled until authorized
// workflows and device readback are implemented.
var configuredDataDirectory = Environment.GetEnvironmentVariable("NL_V3_DATA_DIR");
var storePath = Path.GetFullPath(string.IsNullOrWhiteSpace(configuredDataDirectory)
    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NL", "TorqueV4", "data")
    : configuredDataDirectory);
var installedLicense = new InstalledLicenseStore(storePath);
using IAcquisitionAdapter acquisition = new LicensedAcquisitionAdapter(platform.CreateAcquisition(), installedLicense);
var store = new ToolStore(storePath, () => throw new UnauthorizedAccessException("配置写入尚未接入。"));
var curveStorage = new CurveStorageSettings(storePath);
var history = new HistoryService(store, curveStorage);
using var sensorLive = new SensorLiveBuffer(acquisition.Hardware);
using var alarm = new AlarmRuntime(storePath, store, acquisition.Hardware, platform.CreateAlarmOutput());
acquisition.ConfigureStartupProfiles(() => store.LoadSensors(), (previous, updated) =>
{
    new ToolStore(storePath, () => { }).SaveCalibration(updated, [], expected: previous);
    alarm.RefreshSensors();
});
using var inspection = new InspectionRuntime(acquisition, store, storePath);
using var torqueTests = new TorqueRuntime(acquisition,store,curveStorage,storePath);
using var dailyArchive = new AutomaticDailyArchive(store, curveStorage, storePath, () => torqueTests.Busy);
using var calibrationCapture = new CalibrationCapture(acquisition.Hardware, channel => {
    var snapshot = acquisition.ReadStatus();
    return acquisition.AuthorizationError(LicenseFeatures.Calibration) is null && snapshot.State == 1 && (snapshot.ReadyMask & (1u << channel)) != 0 &&
        snapshot.TimestampNs > 0 && snapshot.SampleCount > 0 && double.IsFinite(snapshot.Channel(channel));
}, authorizationError: () => acquisition.AuthorizationError(LicenseFeatures.Calibration));
IScannerAdapter? scanner = null;
string scannerPath = "";
bool scannerEnabled = true;
var scannerEnabledFile = Path.Combine(storePath, "scanner-enabled.json");
if (File.Exists(scannerEnabledFile)) { try { scannerEnabled = JsonSerializer.Deserialize<bool>(File.ReadAllText(scannerEnabledFile)); } catch (Exception e) { Console.Error.WriteLine(e.Message); scannerEnabled = false; } }
var scannerConfig = Path.Combine(storePath, "scanner-hid-device.txt");
try
{
    scanner = platform.CreateScanner();
    if (scanner is not null) { if (File.Exists(scannerConfig)) { scannerPath = File.ReadAllText(scannerConfig).Trim(); if (scannerPath.Length > 2048) scannerPath = ""; } scanner.Select(scannerEnabled ? scannerPath : ""); }
}
catch (Exception error) { Console.Error.WriteLine("扫码枪服务不可用：" + error.Message); }
using var scannerLifetime = scanner;
using var listener = new HttpListener();
listener.Prefixes.Add(DefaultAddress);
listener.Start();
try { onReady?.Invoke(); }
catch (Exception error) { Console.Error.WriteLine($"未能自动打开浏览器，请手动访问 {DefaultAddress}：" + error.Message); }
Console.WriteLine($"本机开发服务 {DefaultAddress}  (Ctrl+C 退出)");
Console.WriteLine(inspection.Available ? $"{acquisition.Source} 采集适配器已加载；正在加载 EtherCAT ENI 并读取诊断。" : "当前平台无EtherCAT适配器；可管理档案与报表，不能进行硬件点检。");
var router = new ApiRouter(
    platform,
    acquisition,
    reportWriter,
    login,
    storePath,
    store,
    history,
    sensorLive,
    alarm,
    inspection,
    curveStorage,
    torqueTests,
    dailyArchive,
    calibrationCapture,
    scanner,
    scannerPath,
    scannerEnabled,
    scannerEnabledFile,
    scannerConfig,
    installedLicense);
if (platform.Name == "windows" && acquisition.Available && acquisition.Hardware is not null)
    _ = Task.Run(async () =>
    {
        try
        {
            var result = await acquisition.StartAcquisitionAsync();
            if (result != 0) Console.Error.WriteLine($"EtherCAT 自动连接失败（{result}）。");
            else Console.WriteLine("EtherCAT 检查通过，已自动进入 OP 并接收到采样数据。");
        }
        catch (Exception error) { Console.Error.WriteLine("EtherCAT 自动连接失败：" + error.Message); }
    });
while (!router.ShutdownRequested)
{
    var context = await listener.GetContextAsync();
    try
    {
        var body = await router.HandleAsync(context);
        context.Response.ContentLength64 = body.Length;
        await context.Response.OutputStream.WriteAsync(body);
    }
    catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
    finally { context.Response.Close(); }
    if (router.ShutdownRequested) _ = Task.Run(async () => { await Task.Delay(2000); Environment.Exit(0); });
}

}
}
