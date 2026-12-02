using System.Text.Json.Nodes;
using Nl.Torque.Licensing;

internal static class TrialLicenseChecks
{
    internal static void Run(byte[] seed, IReadOnlyDictionary<string, byte[]> keys, LicensePayload payload)
    {
        var root = Path.Combine(Path.GetTempPath(), "nl-trial-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            var data = Path.Combine(root, "data"); var protection = Path.Combine(root, "protection");
            var now = payload.IssuedAt;
            var installed = new InstalledLicenseStore(data, keys, protection);
            Check(!installed.Read(null, now).Authorized && !Directory.Exists(data), "no hardware does not start trial");
            var trial = installed.Read(payload.MachineId, now);
            Check(trial is { Authorized: true, IsTrial: true, Status: "trial" } && trial.ExpiresAt == now.AddDays(7), "first card starts seven-day trial");
            Check(trial.Features.Length == 3 && trial.LicenseId is null, "trial includes all core functions");
            var restart = new InstalledLicenseStore(data, keys, protection);
            Check(restart.Read(payload.MachineId, now.AddDays(3)).ExpiresAt == trial.ExpiresAt, "restart preserves deadline");
            Check(!restart.Read(payload.MachineId, now.AddDays(2)).Authorized, "clock rollback blocked");
            Check(restart.Read(MachineIdentity.FromSerialNumber("other"), now.AddDays(3)).Status == "trial-hardware-mismatch", "card replacement cannot reset trial");
            foreach (var name in new[] { "trial-state.json", "trial-state.backup.json" })
                Tamper(Path.Combine(data, name), now.AddDays(3));
            Check(restart.Read(payload.MachineId, now.AddDays(3)).ExpiresAt == trial.ExpiresAt, "edited trial mirrors cannot extend deadline");
            Directory.Delete(data, true);
            Check(restart.Read(payload.MachineId, now.AddDays(3)).ExpiresAt == trial.ExpiresAt, "deleting data folder cannot restart trial");
            Check(restart.Read(payload.MachineId, now.AddDays(7).AddTicks(-1)).Authorized, "trial valid immediately before expiry");
            Check(restart.Read(payload.MachineId, now.AddDays(7)).Status == "trial-expired", "trial expiry boundary");
            Check(!restart.Read(payload.MachineId, now.AddDays(7).AddSeconds(-30)).Authorized, "expired trial cannot revive");
            Check(!new InstalledLicenseStore(data, keys, protection).Read(payload.MachineId, now.AddDays(8)).Authorized, "expiry survives restart");
            var signed = LicenseDocument.Sign(payload with { ExpiresAt = null }, seed);
            Check(installed.Import(signed, payload.MachineId, now.AddDays(8)) is { Authorized: true, IsTrial: false }, "permanent license replaces trial");
            File.Delete(Path.Combine(data, "license.lic"));
            Check(!restart.Read(payload.MachineId, now.AddDays(8)).Authorized, "license deletion cannot reactivate trial");

            var timedData = Path.Combine(root, "timed"); var timedProtection = Path.Combine(root, "timed-protected");
            var timed = new InstalledLicenseStore(timedData, keys, timedProtection);
            timed.Import(LicenseDocument.Sign(payload, seed), payload.MachineId, now);
            Check(!timed.Read(payload.MachineId, now.AddDays(8)).Authorized, "signed timed license expires");
            Check(!new InstalledLicenseStore(timedData, keys, timedProtection).Read(payload.MachineId, now.AddDays(1)).Authorized, "signed license rollback blocked after restart");
            foreach (var name in new[] { "state.json", "state.backup.json" }) Tamper(Path.Combine(timedProtection, name), now.AddDays(-1));
            Check(!timed.Read(payload.MachineId, now.AddDays(1)).Authorized, "edited protected records fail authentication");
            Check(timed.Import(signed, payload.MachineId, now.AddDays(8)).Authorized, "permanent license remains usable with unavailable trial metadata");

            var blocked = Path.Combine(root, "blocked"); Directory.CreateDirectory(Path.Combine(blocked, "trial-state.lock"));
            var importer = new InstalledLicenseStore(blocked, keys, Path.Combine(root, "blocked-protection"));
            Check(importer.Import(signed, payload.MachineId, now).Authorized, "legacy trial lock cannot invalidate formal import");
            Console.WriteLine("PASS protected trial, signed time rollback, tamper rejection, data deletion and independent formal import");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    private static void Tamper(string path, DateTimeOffset date)
    {
        var envelope = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var body = JsonNode.Parse(Convert.FromBase64String(envelope["Payload"]!.GetValue<string>()))!.AsObject();
        body["StartedAt"] = date.ToString("O"); body["LastSeenAt"] = date.ToString("O"); body["TrialExpired"] = false;
        envelope["Payload"] = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(body.ToJsonString()));
        File.WriteAllText(path, envelope.ToJsonString());
    }
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
}
