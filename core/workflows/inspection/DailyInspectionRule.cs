using Nl.Torque.Models;

namespace Nl.Torque.Services;

public enum DailyInspectionState { NotStarted, InProgress, Passed, Failed }

public static class DailyInspectionRule
{
    internal static TestRecord Snapshot(ToolRecord tool, TestRecord record)
    {
        if ((record.TorqueLowerLimit.HasValue && record.TorqueLowerLimit != tool.LowerLimit) ||
            (record.TorqueUpperLimit.HasValue && record.TorqueUpperLimit != tool.UpperLimit) ||
            ((record.AngleTargetDegrees.HasValue || record.AngleTolerancePercent.HasValue) &&
                (record.AngleTargetDegrees != tool.AngleTargetDegrees || record.AngleTolerancePercent != tool.AngleTolerancePercent)))
            throw new ArgumentException("测量结果与点检参数不一致。");
        return new TestRecord
        {
            ToolId = record.ToolId, RecordingKey = record.RecordingKey, Result = record.Result,
            ResultValue = record.ResultValue, PeakValid = record.PeakValid,
            MeasuredAngleDegrees = record.MeasuredAngleDegrees, EndedAt = record.EndedAt,
            JudgementUsesKgfCentimetres = record.JudgementUsesKgfCentimetres,
            TorqueLowerLimit = tool.LowerLimit, TorqueUpperLimit = tool.UpperLimit,
            AngleTargetDegrees = tool.AngleTargetDegrees, AngleTolerancePercent = tool.AngleTolerancePercent
        };
    }

    internal static string Judge(TestRecord record)
    {
        if (record.JudgementUsesKgfCentimetres is bool unit)
            return TorqueJudgement.Evaluate(record, unit);
        if (!record.PeakValid) return "不合格";
        var torquePasses = record.TorqueLowerLimit is double lower && record.TorqueUpperLimit is double upper &&
            TorqueJudgement.IsWithinLimits(Math.Abs(record.ResultValue), lower, upper, 0);
        if (record.AngleTargetDegrees is null && record.AngleTolerancePercent is null)
            return torquePasses ? "合格" : "不合格";
        if (record.AngleTargetDegrees is not double target || record.AngleTolerancePercent is not double tolerance ||
            !ToolRecord.IsValidAngleRange(target, tolerance) ||
            record.MeasuredAngleDegrees is not double angle || !double.IsFinite(angle)) return "角度未判定";
        var anglePasses = TorqueJudgement.IsWithinLimits(angle, target * (1 - tolerance / 100),
            target * (1 + tolerance / 100), 0);
        return torquePasses && anglePasses ? "合格" : "不合格";
    }

    public static DailyInspectionState Evaluate(IReadOnlyList<double> values, double lower, double upper)
    {
        if (!double.IsFinite(lower) || !double.IsFinite(upper) || lower > upper || values.Any(v => !double.IsFinite(v)))
            throw new ArgumentException("点检数据或目标范围无效。");
        var passed = 0;
        for (var i = 0; i < values.Count; i++)
        {
            if (TorqueJudgement.IsWithinLimits(values[i], lower, upper, 0)) passed++;
            if (passed >= 3)
            {
                if (i != values.Count - 1) throw new ArgumentException("点检通过后不能继续添加结果。");
                return DailyInspectionState.Passed;
            }
        }
        return values.Count == 0 ? DailyInspectionState.NotStarted : DailyInspectionState.InProgress;
    }
}
