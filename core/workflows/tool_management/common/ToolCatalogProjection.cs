using Nl.Torque.Models;

internal static class ToolCatalogProjection
{
    internal static object Tool(ToolRecord x) => new { id = x.Id, name = x.Name, serial = x.SerialNumber, type = x.Type,
        category = x.IsPulseTool ? "pulse" : x.InspectionEnabled ? "inspection" : "torque",
        target = x.Target, threshold = x.Threshold, thresholdPercent = x.Target > 0 ? x.Threshold / x.Target * 100 : (double?)null,
        channel = System.Text.RegularExpressions.Regex.Match(x.Sensor, @"^CH([0-5])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase) is { Success: true } match ? int.Parse(match.Groups[1].Value) : -1,
        tolerance = x.Tolerance, tolerancePercent = x.TorqueTolerancePercent, lower = x.LowerLimit, upper = x.UpperLimit,
        angle = new { targetDegrees = x.AngleTargetDegrees, tolerancePercent = x.AngleTolerancePercent },
        references = new[] { new { value = (x.InvertTorque ? -1 : 1) * x.Threshold, label = "门槛", color = "#8394a4" },
            new { value = (x.InvertTorque ? -1 : 1) * x.Target, label = "目标", color = "#176caa" },
            new { value = (x.InvertTorque ? -1 : 1) * x.LowerLimit, label = "下限", color = "#d58a30" },
            new { value = (x.InvertTorque ? -1 : 1) * x.UpperLimit, label = "上限", color = "#d58a30" } },
        sensor = x.Sensor, mode = x.TestMode,
        calibrationDays = x.CalibrationDays, filter = x.FilterWindowSize, measurementDurationMs = x.MeasurementDurationMs,
        peakSensitivity = x.PeakSensitivity, invert = x.InvertTorque, inspectionEnabled = x.InspectionEnabled,
        productionLine = x.ProductionLine, createdAt = x.CreatedAt };
}
