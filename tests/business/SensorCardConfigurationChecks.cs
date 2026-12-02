using Nl.Torque.Models;
using Nl.Torque.Services;
using Nl.Torque.Sensors;

internal static class SensorCardConfigurationChecks
{
    internal static async Task Run()
    {
        var path = Path.Combine(Path.GetTempPath(), "nl-card-save-" + Guid.NewGuid().ToString("N"));
        try
        {
            var card = new Card(); bool busy = false;
            var workflow = new SensorConfigurationWorkflow(path, _ => busy, () => { }, hardware: card);
            var input = new SensorWrite { Channel = 0, Range = 100, Sensitivity = 2.123456, Identifier = "S0", Filter = 1 };
            await Reject(() => workflow.SaveAsync(input, () => throw new UnauthorizedAccessException()));
            Check(!Directory.Exists(path) && card.Writes == 0, "unauthorized save does not touch storage or hardware");
            busy = true;
            await Reject(() => workflow.SaveAsync(input, () => { }));
            Check(card.Writes == 0, "busy channel rejects writes"); busy = false;
            input.Sensitivity = double.PositiveInfinity;
            await Reject(() => workflow.SaveAsync(input, () => { }));
            Check(card.Writes == 0, "invalid input rejects writes"); input.Sensitivity = 2.123456;
            card.InspectBeforeWrite = () => {
                var journal = new ToolStore(path, () => { }).LoadSensors().Single();
                Check(journal.CalibrationMethod == "hardware-config-unknown", "uncertainty journal precedes hardware write");
            };
            await workflow.SaveAsync(input, () => { });
            var store = new ToolStore(path, () => { });
            Check(card.Mode == 0 && card.Writes == 1 && card.Configuration == new SensorConfiguration(2.1235,100), "save selects structural mode and verifies values");
            Check(store.LoadSensors().Single().CalibrationMethod == "hardware-config-changed", "mode change invalidates calibration");
            Check(store.LoadSensors().Single().RatedOutput == 2.1235, "software configuration retains four decimals");
            using (var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(store.DataDirectory, "calibration.json"))))
            {
                var profile = json.RootElement.GetProperty("sensors")[0].GetProperty("profile");
                Check(profile.GetProperty("rated_output").GetDouble() == 2.1235, "calibration JSON and hardware receive the same rounded sensitivity");
            }
            Check(card.Persists == 0, "channel save does not persist EEPROM");
            var writes = card.Writes;
            var read = await workflow.ReadAsync(0, () => { });
            Check(read == new SensorConfiguration(2.1235,100) && writes == card.Writes, "read does not write");
            card.FailWrite = true;
            input.Range = 200;
            await Reject(() => workflow.SaveAsync(input, () => { }));
            Check(store.LoadSensors().Single().RangeMaximum == 100, "confirmed rollback preserves previous profile");
            card.Uncertain = true;
            await Reject(() => workflow.SaveAsync(input, () => { }));
            Check(store.LoadSensors().Single().CalibrationMethod == "hardware-config-unknown", "uncertain write blocks old calibration");
            card.FailWrite = false; card.Uncertain = false; card.WrongMode = true;
            await Reject(() => workflow.SaveAsync(input, () => { }));
            Check(store.LoadSensors().Single().CalibrationMethod == "hardware-config-unknown", "false success with matrix readback cannot commit");
            card.WrongMode = false;
            bool denyCommit = false;
            card.AfterWrite = () => denyCommit = true;
            await Reject(() => workflow.SaveAsync(input, () => { if (denyCommit) throw new UnauthorizedAccessException("Commit denied"); }));
            Check(card.Mode == 0 && store.LoadSensors().Single().CalibrationMethod == "hardware-config-unknown", "local commit failure leaves durable uncertainty journal");
            card.AfterWrite = null; card.InspectBeforeWrite = null;
            var persistCountBeforeStartup = card.Persists;
            int startupWrites = 0, startupSaves = 0;
            var startupProfile = new TorqueSensorProfile { Channel = 0, RatedOutput = 2, RangeMinimum = -100, RangeMaximum = 100,
                CalibrationDate = DateTime.Today, CalibrationValidUntil = DateTime.Today.AddDays(1), CalibrationMethod = "zero-linear" };
            card.Configuration = new(1,10); card.Mode = 1;
            var onCard = Enumerable.Range(1, 5).ToDictionary(channel => channel, channel =>
                new CalibrationInputConfiguration(new SensorConfiguration(channel + 1, channel * 10), 1, new double[6]));
            var modeWrites = 0;
            CalibrationInputConfiguration ReadOnCard(int channel) =>
                channel == 0 ? card.ReadCalibrationInputAsync(channel).Result : onCard[channel];
            void SetMode(int channel)
            {
                modeWrites++;
                onCard[channel] = onCard[channel] with { Mode = 0 };
            }
            ConfigurationResult WriteSettings(int channel, SensorConfiguration values)
            {
                if (channel != 0) throw new Exception("Unexpected parameter write without a profile");
                startupWrites++;
                return card.WriteConfigurationAsync(channel, values).Result;
            }
            StartupSensorConfiguration.Replay([startupProfile], ReadOnCard, WriteSettings,
                SetMode, (old,updated) => { startupSaves++; Check(updated.RequiresHardwareCalibration, "startup mode change invalidates old calibration"); });
            Check(startupWrites == 1 && startupSaves == 2 && card.Mode == 0 &&
                modeWrites == 5 && onCard.All(x => x.Value.Mode == 0 &&
                    x.Value.Values == new SensorConfiguration(x.Key + 1, x.Key * 10)),
                "all channels reach structural mode while unconfigured channels keep their values");
            startupWrites = startupSaves = 0;
            StartupSensorConfiguration.Replay([startupProfile], ReadOnCard, WriteSettings,
                SetMode, (old,updated) => startupSaves++);
            Check(startupWrites == 1 && startupSaves == 0 && modeWrites == 5,
                "unchanged startup preserves calibration and already structural unconfigured channels");
            Check(card.Persists == persistCountBeforeStartup, "startup replay never saves EEPROM");
            startupWrites = 0; bool rejected = false;
            try { StartupSensorConfiguration.Replay([startupProfile, new TorqueSensorProfile { Channel=1, RatedOutput=double.NaN }],
                ReadOnCard, WriteSettings, SetMode, (a,b) => { }); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected && startupWrites == 0, "all startup profiles are validated before any write");
            card.WrongMode = true; rejected = false;
            try { StartupSensorConfiguration.Replay([startupProfile], ReadOnCard, WriteSettings, SetMode, (a,b) => { }); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected, "startup refuses OP when mode readback is wrong");
            startupWrites = modeWrites = 0;
            onCard[5] = new(new(0, 50), 1, new double[6]);
            rejected = false;
            try { StartupSensorConfiguration.Replay([startupProfile], ReadOnCard, WriteSettings, SetMode, (a,b) => { }); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected && startupWrites == 0 && modeWrites == 0,
                "unusable card sensitivity without a profile stops all startup writes");
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }
    private static async Task Reject(Func<Task> action)
    { try { await action(); } catch { return; } throw new Exception("Expected rejection"); }
    private static void Check(bool value, string description)
    { if (!value) throw new Exception(description); Console.WriteLine("PASS " + description); }
    private sealed class Card : ISensorHardware
    {
        public int Mode = 1, Writes, Persists;
        public bool? EepromOutcome = true;
        public bool FailWrite, Uncertain, WrongMode;
        public Action? InspectBeforeWrite, AfterWrite;
        public SensorConfiguration Configuration = new(1,10);
        public event Action<SensorSample>? SampleCaptured { add { } remove { } }
        public Task<int> StartAsync(string path) => Task.FromResult(0);
        public Task<EepromSaveResult> SaveEepromAsync() { Persists++; return Task.FromResult(new EepromSaveResult(EepromOutcome,true,true,4,5,EepromOutcome is null ? "Unknown outcome" : null)); }
        public Task StopAsync() => Task.CompletedTask;
        public Task<SensorConfiguration> ReadConfigurationAsync(int channel) => Task.FromResult(Configuration);
        public Task<CalibrationInputConfiguration> ReadCalibrationInputAsync(int channel) => Task.FromResult(new CalibrationInputConfiguration(Configuration, Mode, new double[6]));
        public Task<ConfigurationResult> WriteConfigurationAsync(int channel, SensorConfiguration value)
        {
            InspectBeforeWrite?.Invoke(); Writes++;
            var old = Configuration;
            if (!FailWrite) { Configuration = value; Mode = WrongMode ? 1 : 0; }
            AfterWrite?.Invoke();
            return Task.FromResult(new ConfigurationResult(!FailWrite, Uncertain, true, old, Configuration, "Simulated failure"));
        }
        public void Dispose() { }
    }
}
