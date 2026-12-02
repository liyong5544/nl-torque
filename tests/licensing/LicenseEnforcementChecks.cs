using System.Diagnostics;
using System.Text.Json;
using Nl.Torque.Acquisition;
using Nl.Torque.Licensing;
using Nl.Torque.Models;
using Nl.Torque.Sensors;
using Nl.Torque.Services;

internal static class LicenseEnforcementChecks
{
    internal static async Task RunAsync(byte[] seed, IReadOnlyDictionary<string, byte[]> keys, LicensePayload payload)
    {
        var root = Path.Combine(Path.GetTempPath(), "nl-license-enforcement-" + Guid.NewGuid().ToString("N"));
        try
        {
            var installed = new InstalledLicenseStore(root, keys, Path.Combine(root, ".protected"));
            _ = installed.Read(payload.MachineId, payload.IssuedAt.AddDays(-8));
            var clock = new LicenseClock(payload.IssuedAt);
            var raw = new LicenseProbe { MachineId = payload.MachineId };
            using var acquisition = new LicensedAcquisitionAdapter(raw, installed, clock);
            await DeniedAsync(() => acquisition.StartAcquisitionAsync());
            Check(raw.Starts == 0, "unlicensed acquisition never reaches driver");
            var valid = LicenseDocument.Sign(payload, seed);
            installed.Import(valid, payload.MachineId, clock.GetUtcNow());
            await acquisition.StartAcquisitionAsync();
            Check(raw.Starts == 1, "licensed acquisition starts");
            var store = new ToolStore(root, () => { }); store.Initialize();
            store.SaveSensor(new TorqueSensorProfile { Channel = 0, RatedOutput = 2, RangeMinimum = -100, RangeMaximum = 100,
                CalibrationDate = BeijingClock.Today, CalibrationValidUntil = BeijingClock.Today.AddDays(30) });
            var tool = store.SaveTool(new ToolRecord { Name = "授权检查工具", SerialNumber = "LICENSE-CHECK", Type = "数显扳手",
                Sensor = "CH0", Target = 50, Threshold = 10, LowerLimit = 45, UpperLimit = 55,
                TestMode = "最大值", FilterWindowSize = 1, MeasurementDurationMs = 100, InspectionEnabled = true, ProductionLine = "测试线" });
            using var runtime = new TorqueRuntime(acquisition, store, new CurveStorageSettings(root), root);
            await runtime.StartAsync(tool.Id, true, "最大值");
            raw.Emit(50); for (var i = 0; i < 100; i++) raw.Emit(0);
            await Until(() => store.CountHistory(tool.Id) == 1 && runtime.Status.LastResult is not null);
            raw.Emit(40); // A second, incomplete segment must never become a normal history record.
            clock.Now = payload.ExpiresAt!.Value;
            raw.Emit(40);
            await Until(() => !runtime.Status.Running);
            Check(runtime.Status.Error?.Contains("到期") == true, "active torque run reports license expiry");
            Check(store.CountHistory(tool.Id) == 1, "completed history kept and incomplete segment discarded");
            await Until(() => raw.ReadStatus().State == 0);
            Check(acquisition.ReadStatus().State == 0, "expired acquisition stopped and live values hidden");

            payload = payload with { IssuedAt = clock.Now.AddSeconds(1), ExpiresAt = clock.Now.AddDays(7).AddSeconds(1) };
            clock.Now = payload.IssuedAt;
            valid = LicenseDocument.Sign(payload, seed);
            installed.Import(valid, payload.MachineId, clock.Now);
            using var inspection = new InspectionRuntime(acquisition, store, root);
            await inspection.StartAsync(tool.Id);
            raw.Emit(50); clock.Now = payload.ExpiresAt.Value;
            await Until(() => !inspection.Status.Running);
            Check(inspection.Status.Error?.Contains("到期") == true && inspection.Status.Attempts == 0, "unfinished inspection cancelled on expiry");

            payload = payload with { IssuedAt = clock.Now.AddSeconds(1), ExpiresAt = clock.Now.AddDays(7).AddSeconds(1) };
            clock.Now = payload.IssuedAt;
            valid = LicenseDocument.Sign(payload, seed);
            installed.Import(valid, payload.MachineId, clock.Now);
            await acquisition.StartAcquisitionAsync();
            using var capture = new CalibrationCapture(acquisition.Hardware, _ => true,
                authorizationError: () => acquisition.AuthorizationError(LicenseFeatures.Calibration));
            var captureId = capture.Start(0, true);
            clock.Now = payload.ExpiresAt.Value;
            await Until(() => !capture.Busy);
            using (var state = JsonDocument.Parse(JsonSerializer.Serialize(capture.Status(captureId))))
                Check(state.RootElement.GetProperty("state").GetString() == "failed", "calibration point invalidated on expiry");

            payload = payload with { IssuedAt = clock.Now.AddSeconds(1), ExpiresAt = clock.Now.AddDays(7).AddSeconds(1) };
            clock.Now = payload.IssuedAt;
            valid = LicenseDocument.Sign(payload, seed);
            installed.Import(valid, payload.MachineId, clock.Now);
            var acquisitionOnly = SignLegacy(payload with { Features = [LicenseFeatures.Acquisition] }, seed);
            installed.Import(acquisitionOnly, payload.MachineId, clock.Now);
            acquisition.RequireFeature(LicenseFeatures.Acquisition);
            await acquisition.StartAcquisitionAsync();
            acquisition.RequireFeature(LicenseFeatures.TorqueTest);
            acquisition.RequireFeature(LicenseFeatures.Calibration);
            Check(installed.Read(payload.MachineId, clock.Now).Features.Length == 3, "legacy license reports all functions");
            await runtime.StartAsync(tool.Id, false, "最大值");
            runtime.Command("stop");
            await inspection.StartAsync(tool.Id);
            inspection.Stop();
            await acquisition.WriteConfigurationAsync(0, new(2, 100));
            Check(raw.Writes == 1, "legacy acquisition-only license unlocks calibration and all workflows");
            Check(File.ReadAllBytes(Path.Combine(root, "license.lic.previous.lic")).SequenceEqual(valid), "previous valid license backed up");

            // Even a valid license for the replacement card cannot authorize the old open context.
            raw.MachineId = MachineIdentity.FromSerialNumber("REPLACEMENT");
            installed.Import(LicenseDocument.Sign(payload with { MachineId = raw.MachineId }, seed), raw.MachineId, clock.Now);
            var count = 0; acquisition.SampleReceived += _ => count++;
            try { acquisition.RequireFeature(LicenseFeatures.Acquisition); throw new Exception("active context identity change accepted"); }
            catch (LicenseAuthorizationException) { }
            raw.Emit(1); Check(count == 0, "replacement card samples withheld until reconnect");
            await acquisition.StopAcquisitionAsync();
            await acquisition.StartAcquisitionAsync();
            raw.Emit(1); Check(count == 1, "replacement card revalidated on reconnect");
            var sensor = store.LoadSensors().Single();
            TestSampleSnapshot snapshot = new() { State = 1, Ft6AReadyMask = 1, MainCycleUs = 1000, TimestampNs = 1_000_000 };
            using var retryRun = new TorqueTestRun(store, Path.Combine(root, "retry-spool"), () => snapshot, () => true);
            var blocked = Path.Combine(root, "blocked-archive");
            retryRun.Start(tool, sensor, true, blocked);
            var previousResultId = retryRun.Status.LastResult?.Id ?? 0;
            Directory.Delete(blocked); File.WriteAllText(blocked, "blocked");
            void Sample(double value) { snapshot.TimestampNs += 1_000_000; snapshot.Fx = value; retryRun.OnSample(snapshot); }
            Sample(50); for (var i = 0; i < 100; i++) Sample(0);
            await Until(() => retryRun.Status.Phase == "save-failed");
            retryRun.Fail("许可证已到期。");
            File.Delete(blocked); retryRun.RetrySave(resumeAfterSave: false);
            await Until(() => retryRun.Status.LastResult?.Id > previousResultId && retryRun.Status.Phase != "saving");
            Check(!retryRun.Status.Running, "unauthorized save retry finishes without resuming measurement");
            Console.WriteLine("PASS acquisition, torque, inspection, calibration, hardware replacement, backup and save-only retry authorization checks");
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(root, true); }
    }
    // Reproduce an old issued document without using the current all-functions signing policy.
    private static byte[] SignLegacy(LicensePayload payload, byte[] seed)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var signer = new Org.BouncyCastle.Crypto.Signers.Ed25519Signer();
        signer.Init(true, new Org.BouncyCastle.Crypto.Parameters.Ed25519PrivateKeyParameters(seed));
        var domain = System.Text.Encoding.UTF8.GetBytes("NL-TORQUE-LICENSE\nv1\n");
        signer.BlockUpdate(domain, 0, domain.Length);
        signer.BlockUpdate(bytes, 0, bytes.Length);
        return JsonSerializer.SerializeToUtf8Bytes(new { payload = Convert.ToBase64String(bytes), signature = Convert.ToBase64String(signer.GenerateSignature()) });
    }
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static async Task DeniedAsync(Func<Task> action)
    { try { await action(); } catch (LicenseAuthorizationException) { return; } throw new Exception("unlicensed operation was accepted"); }
    private static async Task Until(Func<bool> predicate)
    {
        var watch = Stopwatch.StartNew();
        while (!predicate()) { if (watch.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException("authorization state transition"); await Task.Delay(20); }
    }
    private sealed class LicenseClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class LicenseProbe : IAcquisitionAdapter, ISensorHardware
    {
        public string? MachineId { get; set; }
        public string Source => "license-probe";
        public bool Available => true;
        public ISensorHardware Hardware => this;
        public int Starts, Stops, Writes;
        private AcquisitionStatus status = new() { State = 0, ReadyMask = 1, TimestampNs = 1_000_000, SampleCount = 1, CycleUs = 1000 };
        public event Action<AcquisitionSample>? SampleReceived;
        public event Action<SensorSample>? SampleCaptured;
        public void Emit(double value)
        {
            status.TimestampNs += 1_000_000; status.SampleCount++; status.Fx = value;
            SampleCaptured?.Invoke(new(status.State, 1, status.TimestampNs, 0, [value, 0, 0, 0, 0, 0]));
            SampleReceived?.Invoke(new(status, [value, 0, 0, 0, 0, 0]));
        }
        public Task<int> StartAcquisitionAsync() { Starts++; status.State = 1; return Task.FromResult(0); }
        public Task StopAcquisitionAsync() { Stops++; status.State = 0; return Task.CompletedTask; }
        public Task<int> StartAsync(string configurationPath) => StartAcquisitionAsync();
        public Task StopAsync() => StopAcquisitionAsync();
        public AcquisitionStatus ReadStatus() => status;
        public Task<SensorConfiguration> ReadConfigurationAsync(int channel) => Task.FromResult(new SensorConfiguration(2, 100));
        public Task<ConfigurationResult> WriteConfigurationAsync(int channel, SensorConfiguration configuration) { Writes++; return Task.FromResult(new ConfigurationResult(true, false, true, new(2, 100), configuration, null)); }
        public void Dispose() { }
    }
}
