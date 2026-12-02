using Nl.Torque.Services;
using Nl.Torque.Models;
using Nl.Torque.Sensors;
using Nl.Torque.Acquisition;
using Nl.Torque.Licensing;
using System.Text.Json.Serialization;

[JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
public sealed class CalibrationCaptureRequest
{
    public int Channel { get; set; } = -1;
    public bool Zero { get; set; }
    public long ZeroCaptureId { get; set; }
    public double? Standard { get; set; }
    public string Unit { get; set; } = "N·m";
}

// Owns hardware confirmation, trusted capture identities, fit preview and atomic local commit.
public sealed class CalibrationWorkflow(ToolStore store, CalibrationCapture capture, Func<bool> testing,
    IAcquisitionAdapter? acquisition = null, string? storePath = null, Action? refreshSensors = null)
{
    private int operating;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, Session> sessions = new();
    private sealed class Session(TorqueSensorProfile profile)
    {
        public TorqueSensorProfile Profile = profile;
        public string? MachineId;
        public CalibrationInputConfiguration? MatrixInput;
        public Dictionary<long, Ticket> Tickets = new();
        public Calculation? Calculation;
    }
    private sealed record Ticket(double Standard, long ZeroId);
    private sealed record Calculation(CalibrationFit Fit, CalibrationPoint[] Points);
    public bool Busy => Volatile.Read(ref operating) != 0 || capture.Busy;
    private sealed class Operation(Action release) : IDisposable { public void Dispose() => release(); }
    private IDisposable Enter(Action authorize)
    {
        authorize();
        acquisition?.RequireFeature(LicenseFeatures.Calibration);
        if (Interlocked.CompareExchange(ref operating, 1, 0) != 0) throw new InvalidOperationException("已有标定操作正在进行。");
        try
        {
            if (testing()) throw new InvalidOperationException("请先停止测试或处理待保存结果，再进行标定。");
            if (capture.Busy) throw new InvalidOperationException("已有标定点正在采集，请等待完成。");
            return new Operation(() => Volatile.Write(ref operating, 0));
        }
        catch { Volatile.Write(ref operating, 0); throw; }
    }
    private ToolStore Writer(Action authorize) => new(storePath ?? throw new InvalidOperationException("标定存储未配置。"), authorize);
    private TorqueSensorProfile Sensor(int channel)
    {
        if (channel is < 0 or > 5) throw new ArgumentException("通道无效。");
        return store.LoadSensors().SingleOrDefault(x => x.Channel == channel) ?? throw new ArgumentException("请先保存该通道的传感器配置。");
    }
    private static double Range(TorqueSensorProfile sensor) => Math.Max(Math.Abs(sensor.RangeMinimum), Math.Abs(sensor.RangeMaximum));
    private static SensorConfiguration Expected(TorqueSensorProfile sensor) => new(sensor.RatedOutput, Range(sensor));
    private static bool Matches(SensorConfiguration actual, SensorConfiguration expected) =>
        double.IsFinite(actual.Sensitivity) && actual.Sensitivity > 0 && double.IsFinite(actual.Range) && actual.Range > 0 &&
        Math.Abs(actual.Sensitivity - expected.Sensitivity) <= Math.Max(1e-6, Math.Abs(expected.Sensitivity) * 1e-5) && Math.Abs(actual.Range - expected.Range) <= 1e-4;
    private bool Ready(int channel)
    {
        var state = acquisition!.ReadStatus();
        return state.State == 1 && state.TimestampNs > 0 && state.SampleCount > 0 &&
            (state.ReadyMask & (1u << channel)) != 0 && double.IsFinite(state.Channel(channel));
    }
    private Session Confirmed(int channel)
    {
        var current = Sensor(channel);
        if (!sessions.TryGetValue(channel, out var session)) throw new InvalidOperationException("请先确认该通道的EtherCAT参数。");
        if (session.MachineId != acquisition?.MachineId || current.CalibrationRevision() != session.Profile.CalibrationRevision())
        { Invalidate(channel); throw new InvalidOperationException("传感器配置已改变，请重新确认并采集标定点。"); }
        if (acquisition?.Hardware is null || !Ready(channel))
        { Invalidate(channel); throw new InvalidOperationException("采集通道未就绪，请重新确认并采集标定点。"); }
        return session;
    }
    public void Invalidate(int channel)
    {
        sessions.TryRemove(channel, out _); capture.InvalidateZero(channel);
    }
    public void Reset(int channel, Action authorize)
    {
        using var operation = Enter(authorize);
        Sensor(channel); Invalidate(channel);
    }
    public async Task<object> PrepareAsync(int channel, Action authorize)
    {
        using var operation = Enter(authorize);
        var sensor = Sensor(channel);
        if (acquisition?.Hardware is null || !Ready(channel))
            throw new InvalidOperationException("采集通道未就绪，请检查设备连接后重新打开标定。");
        var input = await acquisition.Hardware.ReadCalibrationInputAsync(channel);
        if (!input.Valid || (!input.IsMatrix && !Matches(input.Values, Expected(sensor))))
            throw new InvalidOperationException("EtherCAT输入与配置不一致，请检查配置。");
        if (Sensor(channel).CalibrationRevision() != sensor.CalibrationRevision() || !Ready(channel))
            throw new InvalidOperationException("通道或配置发生变化，请重新打开标定。");
        if (sessions.TryGetValue(channel, out var existing) &&
            existing.MachineId == acquisition?.MachineId && existing.Profile.CalibrationRevision() == sensor.CalibrationRevision() &&
            (existing.MatrixInput is { } matrix ? matrix.SameMatrix(input) : input.Mode == 0))
            return new { channel, confirmed = true };
        Invalidate(channel);
        sessions[channel] = new(sensor.Copy()) { MachineId = acquisition?.MachineId, MatrixInput = input.IsMatrix ? input : null };
        return new { channel, confirmed = true };
    }
    public object ClearParameters(int channel, Action authorize)
    {
        using var operation = Enter(authorize);
        var previous = Sensor(channel);
        var sensor = previous.Copy();
        sensor.CalibrationSlope = 1; sensor.CalibrationOffset = sensor.ZeroRawOffset = 0;
        sensor.CalibrationDate = sensor.CalibrationValidUntil = sensor.ZeroDriftDate = null;
        sensor.CalibrationZeroRaw = sensor.CalibrationMaximum = null;
        if (!sensor.RequiresHardwareCalibration) sensor.CalibrationMethod = "uncalibrated";
        Writer(authorize).SaveCalibration(sensor, [], expected: previous);
        if (sessions.TryGetValue(channel, out var session))
        {
            if (session.Profile.CalibrationRevision() == previous.CalibrationRevision())
            { session.Profile = sensor.Copy(); session.Calculation = null; }
            else Invalidate(channel);
        }
        try { refreshSensors?.Invoke(); } catch (Exception error) { Console.Error.WriteLine(error); }
        return new { channel, cleared = true };
    }
    public async Task<object> ConfigureAsync(int channel, Action authorize)
    {
        using var operation = Enter(authorize);
        var sensor = Sensor(channel); var expected = Expected(sensor);
        if (!double.IsFinite(expected.Range) || expected.Range <= 0)
            throw new ArgumentException("请先配置有效的标准扭矩量程。");
        var hardware = acquisition?.Hardware ?? throw new InvalidOperationException("当前平台没有可用的EtherCAT驱动。");
        Invalidate(channel);
        var startedHere = false;
        var diagnostic = acquisition!.ReadStatus().State == 3;
        try
        {
            if (!diagnostic && acquisition!.ReadStatus().State != 1)
            {
                startedHere = true;
                var result = await acquisition.StartAcquisitionAsync();
                if (result != 0) throw new InvalidOperationException($"EtherCAT启动失败（{result}）。");
                diagnostic = acquisition.ReadStatus().State == 3;
                if (diagnostic) startedHere = false; // The shared diagnostic connection remains open.
            }
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            bool Running() { var state = acquisition.ReadStatus(); return state.State == 1 && state.TimestampNs > 0 && state.SampleCount > 0; }
            while (!diagnostic && !Running() && deadline.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(50);
            if (!diagnostic && !Running()) throw new InvalidOperationException("等待采集设备在线超时。");
            var input = await hardware.ReadCalibrationInputAsync(channel);
            if (!input.Valid) throw new InvalidOperationException("当前EtherCAT输入无效，标定未启用。");
            if (input.IsMatrix)
            {
                // The existing algorithm maps raw x to the user's standard torque.
                // Card matrix/range values have different meanings and must not be
                // overwritten with the independent sensor's sensitivity/range.
                if (diagnostic) return new { channel, confirmed = false, diagnostic = true,
                    inputMode = "matrix", changed = false, written = false };
                if (!Ready(channel) || Sensor(channel).CalibrationRevision() != sensor.CalibrationRevision())
                    throw new InvalidOperationException("通道或传感器配置已改变，请重新确认。");
                sessions[channel] = new(sensor.Copy()) { MachineId = acquisition?.MachineId, MatrixInput = input };
                return new { channel, confirmed = true, inputMode = "matrix", changed = false,
                    written = false, range = expected.Range };
            }
            if (!double.IsFinite(expected.Sensitivity) || expected.Sensitivity <= 0)
                throw new ArgumentException("请先配置有效的传感器灵敏度。");
            var actual = input.Values;
            var changed = !Matches(actual, expected);
            // An uncertain prior write may mask channel readiness until a verified replay.
            var writeRequired = changed || (!diagnostic && !Ready(channel));
            if (writeRequired)
            {
                // Invalidate durably BEFORE a hardware write, including an uncertain/failed write.
                sensor.InvalidateHardwareCalibration(uncertain: true);
                Writer(authorize).SaveSensor(sensor); refreshSensors?.Invoke();
                var written = await hardware.WriteConfigurationAsync(channel, expected);
                if (!written.Succeeded || written.Uncertain) throw new InvalidOperationException(written.Error ?? "EtherCAT参数写入未确认，请重新确认参数。");
                actual = await hardware.ReadConfigurationAsync(channel);
                if (!Matches(actual, expected)) throw new InvalidOperationException("EtherCAT参数回读与传感器配置不一致，标定未启用。");
            }
            if (diagnostic)
                return new { channel, confirmed = false, diagnostic = true, changed, written = writeRequired, range = actual.Range, sensitivity = actual.Sensitivity };
            deadline.Restart();
            while (!Ready(channel) && deadline.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(50);
            if (!Ready(channel) || Sensor(channel).CalibrationRevision() != sensor.CalibrationRevision())
                throw new InvalidOperationException("通道状态或传感器配置已改变，请重新确认。");
            sessions[channel] = new(sensor.Copy()) { MachineId = acquisition?.MachineId };
            return new { channel, confirmed = true, changed, written = writeRequired, range = actual.Range, sensitivity = actual.Sensitivity };
        }
        catch
        {
            Invalidate(channel);
            if (startedHere) try { await acquisition!.StopAcquisitionAsync(); } catch (Exception e) { Console.Error.WriteLine(e); }
            throw;
        }
    }
    private async Task VerifyAsync(int channel, Session session, Action authorize)
    {
        var actual = await acquisition!.Hardware!.ReadCalibrationInputAsync(channel);
        acquisition.RequireFeature(LicenseFeatures.Calibration);
        var unchanged = session.MatrixInput is { } matrix
            ? matrix.SameMatrix(actual) : actual.Mode == 0 && Matches(actual.Values, Expected(session.Profile));
        if (!unchanged)
        {
            Invalidate(channel);
            var sensor = Sensor(channel); sensor.InvalidateHardwareCalibration(uncertain: true);
            Writer(authorize).SaveSensor(sensor); refreshSensors?.Invoke();
            throw new InvalidOperationException("EtherCAT参数已改变，请重新确认并标定。");
        }
        if (!ReferenceEquals(Confirmed(channel), session)) throw new InvalidOperationException("标定会话已失效。");
    }
    public async Task<long> StartPointAsync(CalibrationCaptureRequest input, Action authorize)
    {
        using var operation = Enter(authorize);
        var session = Confirmed(input.Channel);
        await VerifyAsync(input.Channel, session, authorize);
        if (!input.Zero) ValidatePoint(input, Range(session.Profile), capture.HasCompletedZero(input.Channel, input.ZeroCaptureId));
        var standard = input.Zero ? 0 : MeasurementInput.NewtonMetres(input.Standard!.Value, input.Unit);
        if (input.Zero) session.Tickets.Clear();
        if (session.Tickets.Count >= 64) throw new ArgumentException("每轮最多采集64个标定点，请重置后重新采集。");
        session.Calculation = null;
        var id = capture.Start(input.Channel, input.Zero);
        session.Tickets[id] = new(standard, input.Zero ? id : input.ZeroCaptureId);
        return id;
    }
    // Compatibility raw sampling never creates a trusted calibration ticket.
    public long StartRaw(CalibrationCaptureRequest input, Action authorize)
    {
        using var operation = Enter(authorize);
        Sensor(input.Channel);
        if (sessions.TryGetValue(input.Channel, out var session)) session.Calculation = null;
        return capture.Start(input.Channel, input.Zero);
    }
    public async Task<object> ApplyZeroAsync(CalibrationCaptureRequest input, Action authorize)
    {
        using var operation = Enter(authorize);
        var session = Confirmed(input.Channel);
        await VerifyAsync(input.Channel, session, authorize);
        var id = input.ZeroCaptureId;
        if (!capture.HasCompletedZero(input.Channel, id) ||
            !session.Tickets.TryGetValue(id, out var ticket) || ticket.ZeroId != id || ticket.Standard != 0)
            throw new ArgumentException("请先采集本轮空载零点。");
        var reading = capture.Completed(id);
        if (!reading.Zero || reading.Channel != input.Channel || !double.IsFinite(reading.Raw))
            throw new ArgumentException("零点数据无效。");
        var sensor = session.Profile.Copy();
        // Preserve the existing gain and validity; the sampled zero remains usable for fitting.
        sensor.ZeroRawOffset = reading.Raw;
        if (sensor.CalibrationOffset != 0)
            throw new InvalidOperationException("现有标定 B 非零，请先清除标定参数或重新标定，再清零。");
        sensor.ZeroDriftDate = BeijingClock.Today;
        Writer(authorize).SaveSensor(sensor, expected: session.Profile);
        session.Profile = sensor.Copy();
        session.Calculation = null;
        try { refreshSensors?.Invoke(); } catch (Exception error) { Console.Error.WriteLine(error); }
        return new { channel = input.Channel, zero = reading.Raw, applied = true };
    }
    public async Task<CalibrationFit> CalculateAsync(CalibrationCalculateRequest input, Action authorize)
    {
        using var operation = Enter(authorize);
        var session = Confirmed(input.Channel); session.Calculation = null;
        if (input.ValidDays is < 1 or > 36500 || input.CaptureIds is null || input.CaptureIds.Length is < 2 or > 64 || input.CaptureIds.Distinct().Count() != input.CaptureIds.Length)
            throw new ArgumentException("请选择本轮至少两个有效标定点，有效期为1至36500天。");
        await VerifyAsync(input.Channel, session, authorize);
        var zeroId = input.CaptureIds[0];
        if (!capture.HasCompletedZero(input.Channel, zeroId)) throw new ArgumentException("首行必须为本轮已完成的空载零点。");
        var points = input.CaptureIds.Select((id, i) =>
        {
            if (!session.Tickets.TryGetValue(id, out var ticket) || ticket.ZeroId != zeroId) throw new ArgumentException("标定点不属于本轮采集，请重新采集。");
            var reading = capture.Completed(id);
            if (reading.Channel != input.Channel || reading.Zero != (i == 0)) throw new ArgumentException("标定点通道或顺序无效。");
            return new CalibrationPoint { Sequence = i + 1, HasReading = true, RawValue = reading.Raw,
                StandardTorque = ticket.Standard, CapturedAt = reading.CapturedAt.ToOffset(BeijingClock.Offset).DateTime,
                Phase = i == 0 ? "零点" : "加载" };
        }).ToArray();
        var zero = points[0].RawValue;
        if (!CalibrationFitter.TryFit(points, zero, Range(session.Profile), out var slope, out var error)) throw new ArgumentException(error);
        foreach (var point in points)
        {
            point.ZeroAdjustedRawValue = point.RawValue - zero;
            point.CalculatedTorque = slope * point.ZeroAdjustedRawValue;
            point.Error = point.CalculatedTorque - point.StandardTorque;
        }
        var today = BeijingClock.Today;
        var fit = new CalibrationFit(Guid.NewGuid().ToString("N"), slope, 0, zero, today, today.AddDays(input.ValidDays),
            points.Select(p => new CalibrationFitPoint(p.Sequence, p.StandardTorque, p.RawValue, p.CalculatedTorque, p.Error)).ToArray());
        session.Calculation = new(fit, points);
        return fit;
    }
    public async Task<object> SaveAsync(CalibrationSaveRequest input, Action authorize)
    {
        using var operation = Enter(authorize);
        var session = Confirmed(input.Channel);
        var calculation = session.Calculation;
        if (calculation is null || !string.Equals(calculation.Fit.CalculationId, input.CalculationId, StringComparison.Ordinal))
            throw new ArgumentException("计算结果已失效，请重新计算。");
        await VerifyAsync(input.Channel, session, authorize);
        var fit = calculation.Fit; var sensor = session.Profile.Copy();
        sensor.CalibrationSlope = fit.Slope; sensor.CalibrationOffset = fit.Offset; sensor.ZeroRawOffset = fit.Zero;
        sensor.CalibrationZeroRaw = fit.Zero; sensor.CalibrationMaximum = Range(sensor); sensor.ZeroDriftDate = null;
        sensor.CalibrationDate = fit.CalibrationDate; sensor.CalibrationValidUntil = fit.ValidUntil;
        sensor.CalibrationMethod = session.MatrixInput is { } matrix
            ? matrix.MatrixMethod(input.Channel) : "raw-zero-linear";
        Writer(authorize).SaveCalibration(sensor, calculation.Points, expected: session.Profile);
        session.Profile = sensor.Copy(); session.Calculation = null;
        // The calibration commit has succeeded; a cache refresh failure must not report it as unsaved.
        try { refreshSensors?.Invoke(); } catch (Exception error) { Console.Error.WriteLine("标定已保存，传感器缓存刷新失败：" + error.Message); }
        return new { channel = input.Channel, saved = true, calibrationDate = fit.CalibrationDate, validUntil = fit.ValidUntil };
    }
    public static void ValidatePoint(CalibrationCaptureRequest input, double range, bool hasZero)
    {
        if (!hasZero) throw new ArgumentException("请先采集空载零点。");
        if (input.Standard is not double value || !double.IsFinite(value) || value == 0) throw new ArgumentException("请输入非零标准扭矩。");
        var standard = MeasurementInput.NewtonMetres(value, input.Unit);
        if (standard == 0 || !double.IsFinite(range) || range <= 0 || Math.Abs(standard) > range)
            throw new ArgumentException("标准扭矩超出传感器量程或量程未配置。");
    }
}
