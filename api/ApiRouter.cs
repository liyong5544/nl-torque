using Nl.Torque.Acquisition;
using System.Net;
using System.Text.Json;
using Nl.Torque.Services;
using Nl.Torque.Models;
using Nl.Torque.History;
using Nl.Torque.Sensors;

// Shared request dispatch and dependencies. Feature handlers live under routes/.
internal sealed partial class ApiRouter
{
    private delegate ValueTask<byte[]?> RouteHandler(HttpListenerContext context, string? path, string? token, bool localOrigin);
    private readonly RouteHandler[] handlers;
    private bool shutdownRequested;
    internal bool ShutdownRequested => shutdownRequested;
    private readonly IPlatformServices platform;
    private readonly IAcquisitionAdapter acquisition;
    private readonly IReportPdfWriter reportWriter;
    private readonly LoginService login;
    private readonly Nl.Torque.Licensing.InstalledLicenseStore installedLicense;
    private readonly string storePath;
    private readonly ToolStore store;
    private readonly HistoryService history;
    private readonly SensorLiveBuffer sensorLive;
    private readonly AlarmRuntime alarm;
    private readonly InspectionRuntime inspection;
    private readonly CurveStorageSettings curveStorage;
    private readonly TorqueRuntime torqueTests;
    private readonly AutomaticDailyArchive dailyArchive;
    private readonly CalibrationCapture calibrationCapture;
    private readonly IScannerAdapter? scanner;

    private readonly SensorConfigurationWorkflow sensorConfiguration;
    private readonly CalibrationWorkflow calibrationWorkflow;
    private readonly ToolManagementWorkflow toolConfiguration;
    private readonly ToolTypeConfigurationWorkflow toolTypeConfiguration;
    private readonly ToolImportWorkflow toolImport;
    private readonly StorageSettingsWorkflow storageSettings;

    private readonly ScannerWorkflow scannerWorkflow;
    private readonly ReportExportWorkflow reportExport;
    private readonly InspectionResultsWorkflow inspectionResults;
    private readonly TestOperationsWorkflow testOperations;

    private void RequireEngineer(string? token)
    {
        if (!login.IsEngineer(token)) throw new UnauthorizedAccessException("请先登录工程师账号。");
    }

    internal ApiRouter(
        IPlatformServices platform,
        IAcquisitionAdapter acquisition,
        IReportPdfWriter reportWriter,
        LoginService login,
        string storePath,
        ToolStore store,
        HistoryService history,
        SensorLiveBuffer sensorLive,
        AlarmRuntime alarm,
        InspectionRuntime inspection,
        CurveStorageSettings curveStorage,
        TorqueRuntime torqueTests,
        AutomaticDailyArchive dailyArchive,
        CalibrationCapture calibrationCapture,
        IScannerAdapter? scanner,
        string scannerPath,
        bool scannerEnabled,
        string scannerEnabledFile,
        string scannerConfig,
        Nl.Torque.Licensing.InstalledLicenseStore? licenseStore = null)
    {
        this.platform = platform;
        this.acquisition = acquisition;
        this.reportWriter = reportWriter;
        this.login = login;
        this.storePath = storePath;
        installedLicense = licenseStore ?? new(storePath);
        this.store = store;
        this.history = history;
        this.sensorLive = sensorLive;
        this.alarm = alarm;
        this.inspection = inspection;
        this.curveStorage = curveStorage;
        this.torqueTests = torqueTests;
        this.dailyArchive = dailyArchive;
        this.calibrationCapture = calibrationCapture;
        this.scanner = scanner;
        calibrationWorkflow = new(store, calibrationCapture, () => torqueTests.Busy || inspection.Status.Running || inspection.Status.Phase is "saving" or "save-failed",
            acquisition, storePath, () => alarm.RefreshSensors());
        sensorConfiguration = new(storePath, _ => calibrationWorkflow.Busy || torqueTests.Busy || inspection.Status.Running || inspection.Status.Phase is "saving" or "save-failed",
            () => alarm.RefreshSensors(), channel => calibrationWorkflow.Invalidate(channel), acquisition.Hardware);
        toolConfiguration = new(storePath);
        toolTypeConfiguration = new(storePath);
        toolImport = new(storePath);
        storageSettings = new(curveStorage, () => torqueTests.Busy, () => dailyArchive.RequestCheck());
        scannerWorkflow = new(scanner, storePath, scannerPath, scannerEnabled, scannerEnabledFile, scannerConfig);
        reportExport = new(store, curveStorage, reportWriter);
        inspectionResults = new(store, storePath, inspection.ReadStatus);
        testOperations = new(torqueTests, inspection, () => calibrationWorkflow.Busy);
        handlers = [
            HandleSystemAsync,
            HandleLicenseAsync,
            HandleScannerAsync,
            HandleInspectionAsync,
            HandleCalibrationAsync,
            HandleSensorsAsync,
            HandleTorqueTestsAsync,
            HandleReportsAsync,
            HandleParameterPreviewAsync,
            HandleHistoryAsync,
            HandleAlarmAsync,
            HandleToolImportAsync,
            HandleToolsAsync,
            HandleToolTypesAsync,
            HandleAccountsAsync,
            HandleCatalogReadAsync,
            HandleAcquisitionAsync,
            HandleStaticFilesAsync
        ];
    }

    internal async Task<byte[]> HandleAsync(HttpListenerContext context)
    {
        context.Response.Headers["Cache-Control"] = "no-store";
        var path = context.Request.Url?.AbsolutePath;
        TorqueUnits.UseKgfCentimetres = context.Request.QueryString["unit"] == "kgf·cm";
        var token = context.Request.Cookies["nl_session"]?.Value;
        var origin = context.Request.Headers["Origin"];
        bool localOrigin = origin is BackendHost.LoopbackOrigin or BackendHost.LocalhostOrigin;
        if (RequiredLicense(path, context.Request.HttpMethod) is { } feature &&
            (context.Request.HttpMethod == "GET" || localOrigin))
        {
            try { acquisition.RequireFeature(feature); }
            catch (Nl.Torque.Licensing.LicenseAuthorizationException error)
            {
                context.Response.StatusCode = 403;
                context.Response.ContentType = "application/json; charset=utf-8";
                return JsonSerializer.SerializeToUtf8Bytes(new { error = error.Message, licenseRequired = true });
            }
        }
        foreach (var handler in handlers)
        {
            var body = await handler(context, path, token, localOrigin);
            if (body is not null) return body;
        }
        context.Response.StatusCode = context.Request.HttpMethod == "GET" ? 404 : 405;
        return [];
    }
}
