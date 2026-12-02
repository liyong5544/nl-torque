using Nl.Torque.Models;
using System.Text.RegularExpressions;

namespace Nl.Torque.Services;

public sealed record InspectionQualifiedCurve(double Value, double Duration, double[] Samples)
{
    public int[] SampleIndices { get; init; } = [];
    public int OriginalCount { get; init; }
    public double?[] AngleSamples { get; init; } = [];
    public long HistoryId { get; init; }
    public int MeasurementIndex { get; init; }
    public double? MeasuredAngleDegrees { get; init; }
}

public sealed record InspectionAttemptCurve(int Attempt, string Result, double Value, double Duration, double[] Samples)
{
    public int[] SampleIndices { get; init; } = [];
    public int OriginalCount { get; init; }
    public double?[] AngleSamples { get; init; } = [];
    public long HistoryId { get; init; }
    public int? MeasurementIndex { get; init; }
}

public sealed record InspectionRunStatus(long ToolId, bool Running, bool Passed, int Attempts,
    int Successes, double? Value, string? Result, string Phase, string? Error, string? MeasurementMessage)
{
    public double? LiveTorque { get; init; }
    public double? MeasuredAngleDegrees { get; init; }
    public double? AngleTargetDegrees { get; init; }
    public double? AngleTolerancePercent { get; init; }
    public InspectionQualifiedCurve[] Curves { get; init; } = [];
    public InspectionAttemptCurve[] AttemptCurves { get; init; } = [];
    public string? RunId { get; init; }
}

/// <summary>Continuous automatic test sessions feeding one three-pass inspection. No device or UI dependency.</summary>
public sealed class InspectionAutomaticTest : IDisposable
{
    private readonly object gate = new();
    private readonly InspectionResultStore store;
    private readonly string spoolDirectory;
    private readonly Func<TestSampleSnapshot> lastSnapshot;
    private readonly Func<bool> acquisitionRunning;
    private TestSessionService? session;
    private InspectionWorkflow? workflow;
    private ToolRecord? tool;
    private bool running, passed, disposed;
    private string? error, result, measurementMessage;
    private double? value, measuredAngleDegrees;
    private ulong timestamp, dropped;
    private bool hasSample;
    private int attempts, successes;
    private int channel;
    private readonly List<InspectionQualifiedCurve> curves = [];
    private readonly List<InspectionAttemptCurve> attemptCurves = [];
    private readonly HashSet<string> publishedKeys = new(StringComparer.Ordinal);
    private string? runId;
    private double peakSensitivity = .05;

    public InspectionAutomaticTest(InspectionResultStore store, string spoolDirectory,
        Func<TestSampleSnapshot> lastSnapshot, Func<bool> acquisitionRunning)
    { this.store = store; this.spoolDirectory = spoolDirectory; this.lastSnapshot = lastSnapshot; this.acquisitionRunning = acquisitionRunning; }

    public static int Validate(ToolRecord tool, TorqueSensorProfile sensor)
    {
        var match = Regex.Match(tool.Sensor, @"^CH([0-5])$", RegexOptions.IgnoreCase);
        if (tool.Id <= 0 || !tool.InspectionEnabled || tool.IsPulseTool || string.IsNullOrWhiteSpace(tool.ProductionLine))
            throw new ArgumentException("请选择已配置产线的点检工具。");
        if (!match.Success || int.Parse(match.Groups[1].Value) != sensor.Channel) throw new ArgumentException("工具关联通道或传感器配置无效。");
        if (tool.MeasurementDurationMs is not (100 or 200 or 500) || !Nl.Torque.SignalProcessing.FirstPeakTorqueAlgorithm.IsValidSensitivity(tool.PeakSensitivity))
            throw new ArgumentException("持续时间或峰值灵敏度无效。");
        if (!double.IsFinite(tool.Threshold) || tool.Threshold <= 0 || !double.IsFinite(tool.LowerLimit) ||
            !double.IsFinite(tool.UpperLimit) || tool.LowerLimit <= 0 || tool.UpperLimit < tool.LowerLimit ||
            tool.Threshold >= tool.LowerLimit || tool.TestMode is not ("最大值" or "第一峰值"))
            throw new ArgumentException("点检门槛、上下限或测量模式无效。");
        if (!double.IsFinite(sensor.RatedOutput) || sensor.RatedOutput <= 0 ||
            !double.IsFinite(sensor.RangeMinimum) || !double.IsFinite(sensor.RangeMaximum) ||
            Math.Max(Math.Abs(sensor.RangeMinimum), Math.Abs(sensor.RangeMaximum)) <= 0 ||
            sensor.RequiresHardwareCalibration || !sensor.CalibrationDate.HasValue ||
            !sensor.CalibrationValidUntil.HasValue || sensor.CalibrationValidUntil.Value.Date < BeijingClock.Today ||
            !double.IsFinite(sensor.CalibrationSlope) || sensor.CalibrationSlope == 0 ||
            !double.IsFinite(sensor.CalibrationOffset) || !double.IsFinite(sensor.ZeroRawOffset))
            throw new ArgumentException("请先确认EtherCAT参数并完成有效标定。");
        return sensor.Channel;
    }

    public void SetJudgementUnit(bool useKgfCentimetres) { lock (gate) session?.SetJudgementUnit(useKgfCentimetres); }

    public void Start(ToolRecord selected, TorqueSensorProfile sensor, double? peakSensitivity = null, bool useKgfCentimetres = false)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (running || session?.State is TestSessionState.Saving or TestSessionState.SaveFailed)
                throw new InvalidOperationException("已有点检正在执行或存在未保存结果，请先停止或重试保存。");
            if (!Nl.Torque.SignalProcessing.FirstPeakTorqueAlgorithm.IsValidSensitivity(peakSensitivity ?? selected.PeakSensitivity)) throw new ArgumentException("峰值灵敏度无效。");
            this.peakSensitivity = peakSensitivity ?? selected.PeakSensitivity;
            var selectedChannel = Validate(selected, sensor);
            var snapshot = lastSnapshot();
            if (!acquisitionRunning() || snapshot.State != 1 || snapshot.TimestampNs == 0 ||
                (snapshot.Ft6AReadyMask & (1u << selectedChannel)) == 0)
                throw new InvalidOperationException("关联采集通道尚未就绪。");
            session?.Dispose();
            tool = selected.Copy(); channel = selectedChannel;
            var frozenSensor = sensor.Copy();
            workflow = new InspectionWorkflow(tool, store);
            session = new TestSessionService((record, samples, angles) => Persist(record, samples, angles),
                () => [frozenSensor], acquisitionRunning, lastSnapshot, () => new SampleSpool(spoolDirectory));
            session.SelectTool(tool);
            session.SetJudgementUnit(useKgfCentimetres);
            session.Completed += Completed;
            session.SaveFailed += (_, message) => { lock (gate) { running = false; error = message; } };
            curves.Clear(); attemptCurves.Clear(); publishedKeys.Clear(); runId = Guid.NewGuid().ToString("N");
            attempts = successes = 0; passed = false; value = measuredAngleDegrees = null; result = error = measurementMessage = null;
            timestamp = snapshot.TimestampNs; dropped = snapshot.Ft6ADroppedSamples; hasSample = true;
            if (!session.TryStart(out var reason, automatic: true, peakSensitivity: peakSensitivity)) throw new InvalidOperationException(reason);
            running = true;
        }
    }

    private void Persist(TestRecord record, IReadOnlyList<double> samples, IReadOnlyList<double?> angleSamples)
    {
        lock (gate)
        {
            if (record.DroppedSamples != 0 || record.Result == "采集异常")
                throw new InvalidOperationException("采集异常，本次结果不计入点检。");
            if (publishedKeys.Contains(record.RecordingKey)) return;
            var indices = PreviewIndices(samples);
            var preview = indices.Select(i => samples[i]).ToArray();
            var angles = indices.Select(i => angleSamples.ElementAtOrDefault(i)).ToArray();
            var duration = record.SampleRateHz > 0 ? Math.Max(0, samples.Count - 1) / record.SampleRateHz : 0;
            var qualified = record.Result == "合格" ? new InspectionQualifiedCurve(Math.Abs(record.ResultValue), duration, preview)
                { SampleIndices = indices, OriginalCount = samples.Count, AngleSamples = angles, MeasurementIndex = curves.Count + 1, MeasuredAngleDegrees = record.MeasuredAngleDegrees } : null;
            attemptCurves.EnsureCapacity(attemptCurves.Count + 1);
            if (qualified is not null) curves.EnsureCapacity(curves.Count + 1);
            publishedKeys.EnsureCapacity(publishedKeys.Count + 1);
            workflow!.AcceptCompleted(record); // Idempotent by recording key, including on a failed curve write.
            new MeasurementCurveStore(Path.GetDirectoryName(spoolDirectory)!).SaveInspection(
                workflow.LastSavedId, record.RecordingKey, samples, angleSamples, record.SampleRateHz, record.EndedAt);
            var status = workflow.Status;
            var attempt = new InspectionAttemptCurve(status.Attempts, record.Result, Math.Abs(record.ResultValue), duration, preview)
                { SampleIndices = indices, OriginalCount = samples.Count, AngleSamples = angles, HistoryId = workflow.LastSavedId,
                    MeasurementIndex = record.Result == "合格" ? status.Passed : null };
            if (workflow.LastSavedId > 0)
            {
                for (var i = 0; i < curves.Count; i++) curves[i] = curves[i] with { HistoryId = workflow.LastSavedId };
                for (var i = 0; i < attemptCurves.Count; i++) attemptCurves[i] = attemptCurves[i] with { HistoryId = workflow.LastSavedId };
                if (qualified is not null) qualified = qualified with { HistoryId = workflow.LastSavedId };
            }
            attemptCurves.Add(attempt);
            if (qualified is not null) curves.Add(qualified);
            attempts = status.Attempts; successes = status.Passed;
            passed = status.State == DailyInspectionState.Passed;
            value = Math.Abs(record.ResultValue); measuredAngleDegrees = record.MeasuredAngleDegrees;
            result = record.Result; measurementMessage = record.PeakError;
            publishedKeys.Add(record.RecordingKey);
            if (status.State == DailyInspectionState.Failed)
            {
                running = false;
                error = InspectionWorkflow.AttemptLimitError;
            }
        }
    }

    // Keep bucket extrema in their original order so narrow peaks retain their time.
    private static int[] PreviewIndices(IReadOnlyList<double> samples)
    {
        const int limit = 1200;
        if (samples.Count <= limit) return Enumerable.Range(0, samples.Count).ToArray();
        const int buckets = (limit - 2) / 2;
        var indices = new List<int>(limit) { 0 };
        for (var bucket = 0; bucket < buckets; bucket++)
        {
            var start = 1 + (int)((long)bucket * (samples.Count - 2) / buckets);
            var end = 1 + (int)((long)(bucket + 1) * (samples.Count - 2) / buckets);
            var low = start;
            var high = start;
            for (var i = start + 1; i < end; i++)
            {
                if (samples[i] < samples[low]) low = i;
                if (samples[i] > samples[high]) high = i;
            }
            indices.Add(Math.Min(low, high));
            if (low != high) indices.Add(Math.Max(low, high));
        }
        indices.Add(samples.Count - 1);
        return indices.ToArray();
    }

    private void Completed(object? sender, TestRecord record)
    {
        lock (gate)
        {
            if (disposed || !running) return;
            if (passed) { running = false; return; }
            if (!session!.TryStart(out var reason, automatic: true, peakSensitivity: peakSensitivity)) { running = false; error = reason; }
        }
    }

    public void OnSample(TestSampleSnapshot sample)
    {
        lock (gate)
        {
            if (!running || disposed) return;
            if (sample.State != 1 || (sample.Ft6AReadyMask & (1u << channel)) == 0 || !double.IsFinite(sample.Channel(channel)))
            { Fail("采集通道断开或数据无效，点检已停止。"); return; }
            if (sample.TimestampNs == timestamp) return;
            if (sample.TimestampNs < timestamp) { Fail("采集时间戳重复或回退，点检已停止。"); return; }
            if (hasSample && (sample.Ft6ADroppedSamples != dropped || sample.TimestampNs - timestamp > 1_000_000_000))
            { Fail("检测到丢样或采样中断，点检已停止。"); return; }
            timestamp = sample.TimestampNs; dropped = sample.Ft6ADroppedSamples; hasSample = true;
            session!.OnSample(sample);
        }
    }

    public void Fail(string message) { lock (gate) { if (!running) return; running = false; error = message; if (session?.State is not (TestSessionState.Saving or TestSessionState.SaveFailed)) session?.Cancel(); } }
    public void Stop() { lock (gate) { running = false; session?.Cancel(); } }
    public void RetrySave(bool resumeAfterSave = true)
    {
        lock (gate)
        {
            if (session is null || !session.TryRetrySave(out var message)) throw new InvalidOperationException(session?.LastSaveError ?? "没有需要重试的结果。");
            error = null; running = resumeAfterSave;
        }
    }
    public bool Running { get { lock (gate) return running; } }
    public InspectionRunStatus Status => ReadStatus();
    public InspectionRunStatus ReadStatus(string? knownRunId = null, int afterAttempt = 0, bool includeAttempts = true)
    {
        lock (gate) return new(tool?.Id ?? 0, running, passed, attempts, successes, value, result,
            session?.State == TestSessionState.SaveFailed ? "save-failed" : error is not null ? "error" : passed ? "completed" :
            session?.State == TestSessionState.Saving ? "saving" : running ? "running" : "idle", error, measurementMessage)
        {
            LiveTorque = running ? session?.LiveValue : null,
            MeasuredAngleDegrees = measuredAngleDegrees,
            AngleTargetDegrees = tool?.AngleTargetDegrees,
            AngleTolerancePercent = tool?.AngleTolerancePercent,
            Curves = curves.ToArray(),
            AttemptCurves = includeAttempts ? attemptCurves.Skip(knownRunId == runId ? Math.Max(0, afterAttempt) : 0).ToArray() : [],
            RunId = runId
        };
    }
    public Task DrainAsync() { lock (gate) return session?.DrainAsync() ?? Task.CompletedTask; }
    public void Dispose() { lock (gate) { running = false; disposed = true; session?.Cancel(); session?.Dispose(); } }
}
