using Nl.Torque.Models;

namespace Nl.Torque.Services;

/// <summary>Applies the daily inspection rule to completed, real test-session results.</summary>
public sealed class InspectionWorkflow
{
    public const int MaxAttempts = 20;
    internal const string AttemptLimitError = "已达到20次点检尝试上限，未累计3次合格，本轮点检已停止。";

    private readonly object gate = new();
    private readonly ToolRecord tool;
    private readonly InspectionResultStore store;
    private readonly List<TestRecord> measurements = [];
    private readonly Dictionary<string, (long ToolId, string Result, double Value, bool PeakValid, double? Angle, bool? Unit,
        double? Lower, double? Upper, double? AngleTarget, double? AngleTolerance, DateTimeOffset EndedAt, DailyInspectionState State)> accepted = new(StringComparer.Ordinal);
    private int attempts;
    private DailyInspectionState state = DailyInspectionState.NotStarted;
    public long LastSavedId { get; private set; }
    public InspectionWorkflow(ToolRecord tool, InspectionResultStore store)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(store);
        if (tool.Id <= 0 || !tool.InspectionEnabled || tool.IsPulseTool || string.IsNullOrWhiteSpace(tool.ProductionLine))
            throw new ArgumentException("请选择已配置产线的点检工具。");
        this.tool = tool.Copy();
        this.store = store;
    }
    public (DailyInspectionState State, int Attempts, int Passed) Status
    {
        get { lock (gate) return (state, attempts, measurements.Count); }
    }
    public DailyInspectionState AcceptCompleted(TestRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (gate)
        {
            if (string.IsNullOrWhiteSpace(record.RecordingKey)) throw new ArgumentException("点检测量记录标识无效。");
            if (accepted.TryGetValue(record.RecordingKey, out var previous))
            {
                if (previous.ToolId != record.ToolId || previous.Result != record.Result || previous.Value != record.ResultValue ||
                    previous.PeakValid != record.PeakValid || previous.Angle != record.MeasuredAngleDegrees ||
                    previous.Unit != record.JudgementUsesKgfCentimetres || previous.Lower != record.TorqueLowerLimit ||
                    previous.Upper != record.TorqueUpperLimit || previous.AngleTarget != record.AngleTargetDegrees ||
                    previous.AngleTolerance != record.AngleTolerancePercent || previous.EndedAt != record.EndedAt)
                    throw new ArgumentException("点检测量记录标识冲突。");
                return previous.State;
            }
            if (state == DailyInspectionState.Passed) throw new InvalidOperationException("点检已完成。");
            if (state == DailyInspectionState.Failed) throw new InvalidOperationException(AttemptLimitError);
            if (record.ToolId != tool.Id || record.Result is not ("合格" or "不合格" or "角度未判定") || !double.IsFinite(record.ResultValue))
                throw new ArgumentException("点检测量结果无效。");
            var measurement = DailyInspectionRule.Snapshot(tool, record);
            if (DailyInspectionRule.Judge(measurement) != record.Result)
                throw new ArgumentException("测量结果与点检限值不一致。");
            var proposed = record.Result == "合格" ? measurements.Append(measurement).ToArray() : measurements.ToArray();
            var next = proposed.Length == 3 ? DailyInspectionState.Passed :
                attempts + 1 == MaxAttempts ? DailyInspectionState.Failed : DailyInspectionState.InProgress;
            if (next == DailyInspectionState.Passed)
                LastSavedId = store.SaveCompletedJudged(tool, proposed, record.EndedAt, attempts + 1);
            if (record.Result == "合格") measurements.Add(measurement);
            attempts++;
            state = next;
            accepted.Add(record.RecordingKey, (record.ToolId, record.Result, record.ResultValue, record.PeakValid,
                record.MeasuredAngleDegrees, record.JudgementUsesKgfCentimetres, record.TorqueLowerLimit,
                record.TorqueUpperLimit, record.AngleTargetDegrees, record.AngleTolerancePercent, record.EndedAt, next));
            return next;
        }
    }
}
