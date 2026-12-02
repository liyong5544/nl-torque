using System.Buffers.Binary;
using System.Text.Json;
using Nl.Torque.Models;
using Nl.Torque.Services;

internal static class SessionAngleRecoveryChecks
{
    internal static async Task Run()
    {
        var parent = Path.Combine(Path.GetTempPath(), "nl-angle-recovery-" + Guid.NewGuid().ToString("N"));
        try
        {
            var ready = new TestSampleSnapshot { Ft6AReadyMask = 1, MainCycleUs = 1000 };
            var sensor = new TorqueSensorProfile { Channel = 0, CalibrationSlope = 1 };
            var tool = new ToolRecord { Id = 1, Target = 10, Threshold = 2, LowerLimit = 8,
                UpperLimit = 12, Sensor = "CH0", TestMode = "最大值", FilterWindowSize = 1 };
            var fail = true;
            using var session = new TestSessionService((_, _) =>
            {
                if (fail) throw new IOException("simulated save failure");
            }, () => [sensor], () => true, () => ready, parent);
            session.SelectTool(tool);
            if (!session.TryStart(out var error, 1)) throw new Exception(error);
            void Sample(int index, double torque, double? angle) => session.OnSample(new TestSampleSnapshot
            {
                TimestampNs = (ulong)index * 1_000_000, MainCycleUs = 1000, Fx = torque, AngleDegrees = angle
            });
            Sample(1, 1, null); Sample(2, 10, 0); Sample(3, 0, -12.5);
            try { await session.DrainAsync(); throw new Exception("expected save failure"); }
            catch (IOException) { }
            var recovery = session.FailedWaveformDirectory ?? throw new Exception("missing recovery directory");
            var angles = TestSessionService.ReadRecoveryAngles(recovery);
            if (angles is null || !angles.SequenceEqual(new double?[] { null, 0, -12.5 }))
                throw new Exception("angle recovery lost null/zero/value or sample alignment");
            var raw = File.ReadAllBytes(Path.Combine(recovery, "samples-000001.f64le"));
            var torqueValues = Enumerable.Range(0, raw.Length / 8).Select(i =>
                BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(i * 8, 8))));
            if (!torqueValues.SequenceEqual(new[] { 1d, 10, 0 })) throw new Exception("torque staging changed");
            var manifestPath = Path.Combine(recovery, "record.json");
            var originalManifest = File.ReadAllText(manifestPath);
            using (var manifest = JsonDocument.Parse(originalManifest))
                if (manifest.RootElement.GetProperty("AngleSampleCount").GetInt32() != 3 ||
                    manifest.RootElement.GetProperty("AngleSampleFile").GetString() != "angles.json")
                    throw new Exception("angle manifest mismatch");
            var anglePath = Path.Combine(recovery, "angles.json");
            var originalAngles = File.ReadAllText(anglePath);
            File.WriteAllText(anglePath + ".tmp", "[999]");
            if (!TestSessionService.ReadRecoveryAngles(recovery)!.SequenceEqual(angles))
                throw new Exception("uncommitted temporary angle file was read");
            File.Delete(anglePath + ".tmp");
            File.WriteAllText(anglePath, "[null,0]");
            try { TestSessionService.ReadRecoveryAngles(recovery); throw new Exception("truncated angle data accepted"); }
            catch (InvalidDataException) { }
            File.WriteAllText(anglePath, originalAngles);
            File.WriteAllText(manifestPath, "{\"Version\":1,\"LogicalSampleCount\":3,\"AngleSampleCount\":3}");
            if (TestSessionService.ReadRecoveryAngles(recovery) is not null)
                throw new Exception("legacy manifest must not invent missing angle data");
            File.WriteAllText(manifestPath, "{\"Version\":1,\"LogicalSampleCount\":3,\"AngleSampleCount\":3," +
                "\"AngleSampleFile\":\"angles.json\",\"AngleSampleEncoding\":\"json-nullable-f64-v1\"}");
            if (!TestSessionService.ReadRecoveryAngles(recovery)!.SequenceEqual(angles))
                throw new Exception("version 1 angle sidecar compatibility");
            File.WriteAllText(manifestPath, "{\"Version\":2,\"LogicalSampleCount\":3,\"AngleSampleCount\":3}");
            try { TestSessionService.ReadRecoveryAngles(recovery); throw new Exception("incomplete v2 manifest accepted"); }
            catch (InvalidDataException) { }
            File.WriteAllText(manifestPath, originalManifest);
            fail = false;
            if (!session.TryRetrySave(out error)) throw new Exception(error);
            await session.DrainAsync();
            if (Directory.Exists(recovery)) throw new Exception("successful retry left staging files");
            await CheckAngleStageFailure(parent, ready, sensor, tool, nonFinite: true);
            await CheckAngleStageFailure(parent, ready, sensor, tool, nonFinite: false);
            Console.WriteLine("PASS session angle recovery and legacy compatibility");
        }
        finally { if (Directory.Exists(parent)) Directory.Delete(parent, true); }
    }

    private static async Task CheckAngleStageFailure(string parent, TestSampleSnapshot ready,
        TorqueSensorProfile sensor, ToolRecord tool, bool nonFinite)
    {
        var caseParent = Path.Combine(parent, nonFinite ? "nonfinite" : "write-failure");
        var persistCalled = false;
        using var session = new TestSessionService((_, _) => persistCalled = true,
            () => [sensor], () => true, () => ready, caseParent);
        session.SelectTool(tool);
        if (!session.TryStart(out var error, 1)) throw new Exception(error);
        var recovery = Directory.GetDirectories(caseParent).Single();
        if (!nonFinite)
        {
            File.WriteAllText(Path.Combine(recovery, "angles.json"), "[123,456]");
            Directory.CreateDirectory(Path.Combine(recovery, "angles.json.tmp"));
        }
        session.OnSample(new TestSampleSnapshot { TimestampNs = 1_000_000, MainCycleUs = 1000,
            Fx = 10, AngleDegrees = nonFinite ? double.NaN : 0 });
        session.OnSample(new TestSampleSnapshot { TimestampNs = 2_000_000, MainCycleUs = 1000,
            Fx = 0, AngleDegrees = null });
        try { await session.DrainAsync(); throw new Exception("expected angle staging failure"); }
        catch (IOException) { }
        if (persistCalled || session.State != TestSessionState.SaveFailed || session.FailedWaveformDirectory != recovery)
            throw new Exception("angle staging failure was not retained");
        var raw = File.ReadAllBytes(Path.Combine(recovery, "samples-000001.f64le"));
        if (raw.Length != 16 || BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(raw)) != 10 ||
            BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(8))) != 0)
            throw new Exception("torque was not sealed after angle failure");
        using (var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(recovery, "record.json"))))
        {
            var root = manifest.RootElement;
            if (root.GetProperty("Version").GetInt32() != 2 ||
                root.GetProperty("TorqueSampleStatus").GetString() != "sealed" ||
                root.GetProperty("AngleSampleStatus").GetString() != "unavailable" ||
                root.TryGetProperty("AngleSampleFile", out _) || root.TryGetProperty("AngleSampleEncoding", out _))
                throw new Exception("angle staging failure manifest is misleading");
        }
        try { TestSessionService.ReadRecoveryAngles(recovery); throw new Exception("unavailable angles accepted"); }
        catch (InvalidDataException) { }
        if (!nonFinite)
        {
            Directory.Delete(Path.Combine(recovery, "angles.json.tmp"));
            if (!session.TryRetrySave(out error)) throw new Exception(error);
            await session.DrainAsync();
            if (!persistCalled || Directory.Exists(recovery)) throw new Exception("angle staging retry did not recover");
        }
    }
}
