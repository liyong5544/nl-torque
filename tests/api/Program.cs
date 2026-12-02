using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Nl.Torque.Acquisition;
using Nl.Torque.Licensing;
using Nl.Torque.Sensors;
using Nl.Torque.Services;

// Exercise the router with an idle fake acquisition device and uninitialized isolated stores.
var scanner = new ProbeScanner();
var acquisition = new ProbeAcquisition();
var isolatedDirectory = Path.Combine(Path.GetTempPath(), "nl-api-check-" + Guid.NewGuid().ToString("N"));
var signingKey = new Org.BouncyCastle.Crypto.Parameters.Ed25519PrivateKeyParameters(
    System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
var licenseStore = new InstalledLicenseStore(isolatedDirectory,
    new Dictionary<string, byte[]> { ["api-check"] = signingKey.GeneratePublicKey().GetEncoded() },
    Path.Combine(isolatedDirectory, "license-protection", "state"));
var isolatedStore = new ToolStore(isolatedDirectory, () => { });
var isolatedCurves = new CurveStorageSettings(isolatedDirectory);
using var inspectionRuntime = new InspectionRuntime(acquisition, isolatedStore, isolatedDirectory);
using var torqueRuntime = new TorqueRuntime(acquisition, isolatedStore, isolatedCurves, isolatedDirectory);
var router = new ApiRouter(
    platform: new UnavailablePlatformServices(), acquisition: acquisition, reportWriter: null!, login: null!,
    storePath: isolatedDirectory, store: null!, history: null!, sensorLive: null!, alarm: null!, inspection: inspectionRuntime,
    curveStorage: null!, torqueTests: torqueRuntime, dailyArchive: null!, calibrationCapture: null!,
    scanner: scanner, scannerPath: "probe", scannerEnabled: true, scannerEnabledFile: "", scannerConfig: "", licenseStore: licenseStore);
var reservation = new TcpListener(IPAddress.Loopback, 0);
reservation.Start();
var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
reservation.Stop();
using var listener = new HttpListener();
listener.Prefixes.Add($"http://127.0.0.1:{port}/");
listener.Start();
var server = Serve();
using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
    { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(5) };
try
{
    using var current = await Send(HttpMethod.Get, "/api/v1/acquisition/status", HttpStatusCode.OK);
    using var legacy = await Send(HttpMethod.Get, "/api/v1/windows/status", HttpStatusCode.OK);
    var currentText = await current.Content.ReadAsStringAsync();
    Check(currentText == await legacy.Content.ReadAsStringAsync(), "新旧采集状态地址响应一致");
    using (var state = JsonDocument.Parse(currentText))
        Check(state.RootElement.GetProperty("channels").GetArrayLength() == 6 &&
            state.RootElement.GetProperty("source").GetString() == "probe", "状态响应仍保留通道和来源");
    using (var diagnostic = await Send(HttpMethod.Get, "/api/v1/acquisition/diagnostics", HttpStatusCode.OK))
        Check(await diagnostic.Content.ReadAsStringAsync() == "null", "未建立诊断时返回未知，不伪造零值参数");
    foreach (var diagnosticPath in new[] { "/api/v1/acquisition/diagnostics/refresh", "/api/v1/acquisition/enter-op", "/api/v1/acquisition/return-preop" })
    {
        using var response = await Send(HttpMethod.Post, diagnosticPath, HttpStatusCode.Forbidden);
        Check(acquisition.StartCalls == 0, "无本机来源的诊断控制请求不触发设备操作: " + diagnosticPath);
    }
    using (var license = await Send(HttpMethod.Get, "/api/v1/license", HttpStatusCode.OK))
    using (var data = JsonDocument.Parse(await license.Content.ReadAsStringAsync()))
        Check(!data.RootElement.GetProperty("authorized").GetBoolean(), "未登录可读取未授权状态");
    using (var deniedLicense = await Send(HttpMethod.Post, "/api/v1/license", HttpStatusCode.Forbidden)) { }
    using (var badLicense = await Send(HttpMethod.Post, "/api/v1/license", HttpStatusCode.BadRequest, "{}", true)) { }
    using (var largeLicense = await Send(HttpMethod.Post, "/api/v1/license", HttpStatusCode.BadRequest, new string('x', 16385), true)) { }
    using var devices = await Send(HttpMethod.Get, "/api/v1/scanner/devices", HttpStatusCode.OK);
    using (var data = JsonDocument.Parse(await devices.Content.ReadAsStringAsync()))
        Check(data.RootElement.GetProperty("status").GetString() == "connected", "扫码选择状态跨请求保留");
    using var events = await Send(HttpMethod.Get, "/api/v1/scanner/events?after=0", HttpStatusCode.OK);
    using (var data = JsonDocument.Parse(await events.Content.ReadAsStringAsync()))
        Check(data.RootElement.GetProperty("events")[0].GetProperty("text").GetString() == "ABC-001", "扫码事件保持原响应格式");
    foreach (var path in new[] { "/api/v1/acquisition/status", "/api/v1/windows/status", "/assets/report-torque-cal.png", "/", "/missing" })
    {
        using var response = await Send(HttpMethod.Post, path, HttpStatusCode.MethodNotAllowed);
        Check((await response.Content.ReadAsByteArrayAsync()).Length == 0, "错误请求方法返回空响应: " + path);
    }
    using var denied = await Send(HttpMethod.Post, "/api/v1/scanner/enabled", HttpStatusCode.Forbidden);
    Check(scanner.SelectCalls == 0, "无本机来源的写请求被拒绝且不操作设备");

    const string unitPath = "/api/v1/tests/judgement-unit";
    await CheckUnit("N·m", "初始权威单位");
    using (var updated = await Send(HttpMethod.Post, unitPath, HttpStatusCode.OK, """{"unit":"kgf·cm"}""", true))
    using (var data = JsonDocument.Parse(await updated.Content.ReadAsStringAsync()))
        Check(data.RootElement.GetProperty("ok").GetBoolean() && data.RootElement.GetProperty("unit").GetString() == "kgf·cm", "本地 JSON 更新单位并返回确认值");
    await CheckUnit("kgf·cm", "另一标签读取同一权威单位");
    foreach (var invalid in new[] { "{}", """{"unit":null}""", """{"unit":"Nm"}""", """{"unit":""}""", """{"unit":true}""", "{" })
    {
        using var rejected = await Send(HttpMethod.Post, unitPath, HttpStatusCode.BadRequest, invalid, true);
        await CheckUnit("kgf·cm", "无效单位或 JSON 不改变权威状态");
    }
    using (var rejected = await Send(HttpMethod.Post, unitPath, HttpStatusCode.Forbidden, """{"unit":"N·m"}""")) { }
    await CheckUnit("kgf·cm", "无 Origin 的写请求不改变单位");
    foreach (var origin in new[] { "http://localhost:18765", "http://127.0.0.1:18765", "http://127.0.0.1:18766.evil.example", "https://localhost:18766", "null" })
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, unitPath) { Content = new StringContent("""{"unit":"N·m"}""", Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("Origin", origin);
        using var rejected = await client.SendAsync(request);
        Check(rejected.StatusCode == HttpStatusCode.Forbidden, "拒绝非白名单来源 " + origin);
        await CheckUnit("kgf·cm", "跨来源请求未改变权威单位");
    }
    foreach (var content in new HttpContent[] { new StringContent(""), new StringContent("{}", Encoding.UTF8, "text/plain"), new StringContent(new string(' ', 4097), Encoding.UTF8, "application/json") })
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, unitPath) { Content = content };
        request.Headers.Add("Origin", "http://127.0.0.1:18766");
        using var rejected = await client.SendAsync(request);
        Check(rejected.StatusCode == HttpStatusCode.Forbidden, "拒绝空、超长或非 JSON 单位请求");
        await CheckUnit("kgf·cm", "非法请求体未改变权威单位");
    }
    using (var updated = await Send(HttpMethod.Post, unitPath, HttpStatusCode.OK, """{"unit":"N·m"}""", true)) { }
    await CheckUnit("N·m", "另一标签更新后全局读取最新权威单位");
    using (var wrongMethod = await Send(HttpMethod.Put, unitPath, HttpStatusCode.MethodNotAllowed)) { }
    Check(acquisition.StartCalls == 0 && !Directory.Exists(isolatedDirectory), "单位请求不启动采集或初始化存储");
    using var missing = await Send(HttpMethod.Get, "/missing", HttpStatusCode.NotFound);
    using var missingAsset = await Send(HttpMethod.Get, "/assets/tool-uploads/invalid", HttpStatusCode.NotFound);
    using var shutdownGet = await Send(HttpMethod.Get, "/api/v1/shutdown", HttpStatusCode.NotFound);
    foreach (var path in new[] { "/api/v1/history/curves", "/api/v1/history/statistics", "/api/v1/tools/resolve-scan",
        "/api/v1/tools/preview-limits", "/api/v1/reports/preview", "/api/v1/inspection/day-table", "/api/v1/inspection/table-export", "/api/v1/calibration/capture-point",
        "/api/v1/calibration/configure", "/api/v1/calibration/calculate", "/api/v1/calibration/save", "/api/v1/calibration/reset" })
    {
        using var get = await Send(HttpMethod.Get, path, HttpStatusCode.NotFound);
        using var post = await Send(HttpMethod.Post, path, HttpStatusCode.Forbidden);
    }
    using (var preview = await Send(HttpMethod.Post, "/api/v1/tools/preview-limits", HttpStatusCode.OK,
        """{"target":"100","tolerance":"3","unit":"kgf·cm"}""", true))
    using (var data = JsonDocument.Parse(await preview.Content.ReadAsStringAsync()))
        Check(Math.Abs(data.RootElement.GetProperty("lower").GetDouble() - 97 * Nl.Torque.Services.TorqueUnits.NewtonMetresPerKgfCentimetre) < 1e-9, "HTTP参数预览接受网页原始字符串并在后端换算单位");
    using var invalidPreview = await Send(HttpMethod.Post, "/api/v1/tools/preview-limits", HttpStatusCode.BadRequest, """{"target":"","tolerance":"3"}""", true);
    using var pulsePreview = await Send(HttpMethod.Post, "/api/v1/pulse-tools/preview-limits", HttpStatusCode.MethodNotAllowed, """{"target":"22","useDefaultTolerance":true}""", true);
    using var blankReport = await Send(HttpMethod.Post, "/api/v1/reports/preview", HttpStatusCode.OK, """{"category":"torque","templateOnly":true}""", true);
    Check(!router.ShutdownRequested && acquisition.StartCalls == 0, "只读路由不触发退出或采集启动");

    acquisition.MachineId = MachineIdentity.FromSerialNumber("APICHECK123");
    var payload = LicensePayload.CreateSevenDay(acquisition.MachineId, "API 测试", "api-check", DateTimeOffset.UtcNow.AddSeconds(-1));
    var signedLicense = Encoding.UTF8.GetString(LicenseDocument.Sign(payload, signingKey.GetEncoded()));
    using var imported = await Send(HttpMethod.Post, "/api/v1/license", HttpStatusCode.OK, signedLicense, true);
    using var importedStatus = JsonDocument.Parse(await imported.Content.ReadAsStringAsync());
    Check(importedStatus.RootElement.GetProperty("authorized").GetBoolean(), "导入签名测试许可证成功");

    using var polled = await Send(HttpMethod.Get, "/api/v1/acquisition/status", HttpStatusCode.OK);
    using var polledStatus = JsonDocument.Parse(await polled.Content.ReadAsStringAsync());
    var polledLicense = polledStatus.RootElement.GetProperty("license");
    Check(polledLicense.TryGetProperty("authorized", out var authorized) && authorized.GetBoolean() &&
        polledLicense.GetProperty("status").GetString() == "valid" &&
        polledLicense.GetProperty("licenseId").GetString() == importedStatus.RootElement.GetProperty("licenseId").GetString(),
        "采集状态轮询沿用导入接口的授权字段格式，并保持已授权");
}
finally
{
    listener.Close();
    await server;
    if (Directory.Exists(isolatedDirectory)) Directory.Delete(isolatedDirectory, recursive: true);
}

async Task CheckUnit(string expected, string description)
{
    using var response = await Send(HttpMethod.Get, "/api/v1/tests/judgement-unit", HttpStatusCode.OK);
    using var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    Check(data.RootElement.GetProperty("unit").GetString() == expected, description);
}
async Task<HttpResponseMessage> Send(HttpMethod method, string path, HttpStatusCode expected, string payload = "{}", bool localOrigin = false)
{
    using var request = new HttpRequestMessage(method, path);
    if (method == HttpMethod.Post) request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
    if (localOrigin) request.Headers.Add("Origin", "http://localhost:18766");
    var response = await client.SendAsync(request);
    if (response.StatusCode != expected) throw new Exception($"{method} {path}: expected {expected}, got {response.StatusCode}");
    Check(response.Headers.CacheControl?.NoStore == true, "保留禁止缓存响应头: " + path);
    return response;
}
async Task Serve()
{
    while (listener.IsListening)
    {
        HttpListenerContext context;
        try { context = await listener.GetContextAsync(); }
        catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { break; }
        try
        {
            var body = await router.HandleAsync(context);
            context.Response.ContentLength64 = body.Length;
            await context.Response.OutputStream.WriteAsync(body);
        }
        catch (Exception e) { Console.Error.WriteLine(e); context.Response.StatusCode = 500; }
        finally { context.Response.Close(); }
    }
}
static void Check(bool condition, string description)
{
    if (!condition) throw new Exception(description);
    Console.WriteLine("PASS " + description);
}
sealed class ProbeAcquisition : IAcquisitionAdapter
{
    public int StartCalls;
    public string? MachineId { get; set; }
    public string Source => "probe";
    public bool Available => true;
    public ISensorHardware? Hardware => null;
    public Task StopAcquisitionAsync() => Task.CompletedTask;
    public Task<int> StartAcquisitionAsync() { StartCalls++; return Task.FromResult(0); }
    public event Action<AcquisitionSample>? SampleReceived { add { } remove { } }
    public AcquisitionStatus ReadStatus() => new() { State = 1, ReadyMask = 63, TimestampNs = 1, SampleCount = 1 };
    public void Dispose() { }
}
sealed class ProbeScanner : IScannerAdapter
{
    public int SelectCalls;
    public event Action<string>? TextReceived { add { } remove { } }
    public ScannerDevice[] Devices() => [new("probe", "probe scanner")];
    public void Select(string path) => SelectCalls++;
    public (long Cursor, (long Id, string Text)[] Items) Read(long after) => (1, [(1, "ABC-001")]);
    public void Dispose() { }
}
