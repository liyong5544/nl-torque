using Nl.Torque.Models;

namespace Nl.Torque.Services;

public static class TorqueReportStatisticsWorkflow
{
    public static ReportStatistics Calculate(ToolRecord tool,
        IReadOnlyList<TestRecord> records)
    {
        var values = records.Select(record => Math.Abs(record.ResultValue)).ToArray();
        var mean = values.Average();
        var variance = values.Length > 1
            ? values.Sum(value => Math.Pow(value - mean, 2)) / (values.Length - 1)
            : 0;
        var standardDeviation = Math.Sqrt(variance);
        var cm = standardDeviation > 0
            ? (tool.UpperLimit - tool.LowerLimit) / (6 * standardDeviation) : (double?)null;
        var cmk = standardDeviation > 0
            ? Math.Min(tool.UpperLimit - mean, mean - tool.LowerLimit) /
              (3 * standardDeviation) : (double?)null;
        var passed = records.Count(record => (record.IsPulseMeasurement ? record.DisplayResult : record.Result) == "合格");
        return new ReportStatistics(values.Min(), values.Max(), mean,
            standardDeviation, cm, cmk, passed);
    }

}
