using Nl.Torque.Models;

namespace Nl.Torque.Sensors;

public static class CalibrationFitter
{
    // Least squares with the measured zero as the fixed origin: T = K * (x - zero).
    // Fit card readings against standards, before applying any software calibration.
    public static bool TryFit(IReadOnlyList<CalibrationPoint> points, double zero,
        double ratedRange, out double slope, out string error)
    {
        var maximum = ratedRange;
        slope = 0;
        error = "";
        if (!double.IsFinite(zero) || !double.IsFinite(maximum) || maximum <= 0)
            error = "请先采集本轮空载零点，并确认传感器额定量程。";
        else if (points.Count < 2 || points.Any(p => !p.HasReading))
            error = "至少需要两个标定点；请完成各点采集后再计算。";
        else if (points.Any(p => !double.IsFinite(p.RawValue) || !double.IsFinite(p.StandardTorque)))
            error = "标定点包含无效数值。";
        else if (points[0].StandardTorque != 0 || points[0].RawValue != zero)
            error = "首行必须是本轮实际采集的空载零点。";
        else if (points.Any(p => Math.Abs(p.StandardTorque) > maximum + maximum * 1e-12))
            error = "标准扭矩超过传感器额定量程，请检查负载。";
        if (error.Length > 0) return false;

        var loads = points.Skip(1).ToArray();
        if (!loads.Any(p => p.StandardTorque != 0))
        {
            error = "标定需要一个空载零点和至少一个非零负载点。";
            return false;
        }
        var deviations = loads.Select(p => p.RawValue - zero).ToArray();
        var scale = deviations.Max(d => Math.Abs(d));
        var resolutionFloor = Math.Max(1, Math.Max(Math.Abs(zero), loads.Max(p => Math.Abs(p.RawValue)))) * 1e-12;
        if (!double.IsFinite(scale) || scale <= resolutionFloor ||
            loads.Any(p => p.StandardTorque != 0 && Math.Abs(p.RawValue - zero) <= resolutionFloor))
        {
            error = "负载读数与零点相同或过于接近，请检查加载、接线及采集范围。";
            return false;
        }
        // Normalization avoids squaring a very large or small raw electrical value.
        var torqueScale = loads.Max(p => Math.Abs(p.StandardTorque));
        double numerator = 0, denominator = 0;
        for (var i = 0; i < loads.Length; i++)
        {
            var d = deviations[i] / scale;
            numerator += d * (loads[i].StandardTorque / torqueScale);
            denominator += d * d;
        }
        slope = numerator / denominator * (torqueScale / scale);
        var fittedSlope = slope;
        if (!double.IsFinite(slope) || slope == 0 ||
            points.Any(p => !double.IsFinite(fittedSlope * (p.RawValue - zero)) ||
                            !double.IsFinite(fittedSlope * (p.RawValue - zero) - p.StandardTorque)))
        {
            error = "无法得到有效斜率，请检查原始读数、标准值和方向。";
            slope = 0;
            return false;
        }
        return true;
    }

    // Standalone arithmetic regression check; never opens hardware or the production store.
    internal static bool SelfTest()
    {
        static CalibrationPoint Point(double raw, double torque) => new()
            { RawValue = raw, StandardTorque = torque, HasReading = true };
        var points = new[] { Point(2, 0), Point(82, 100) };
        if (!TryFit(points, 2, 100, out var k, out _) || Math.Abs(k - 1.25) > 1e-12) return false;
        points[1].RawValue = -78;
        if (!TryFit(points, 2, 100, out k, out _) || Math.Abs(k + 1.25) > 1e-12) return false;
        var multiple = new[] { Point(2, 0), Point(42, 50), Point(82, 100), Point(2, 0) };
        if (!TryFit(multiple, 2, 100, out k, out _) || Math.Abs(k - 1.25) > 1e-12) return false;
        var repeated = new[] { Point(2, 0), Point(42, 50), Point(42, 50) };
        if (!TryFit(repeated, 2, 100, out k, out _) || Math.Abs(k - 1.25) > 1e-12) return false;
        var returned = new[] { Point(0, 0), Point(1, 2), Point(1, 0) };
        returned[2].Phase = "复核";
        if (!TryFit(returned, 0, 2, out k, out _) || Math.Abs(k - 1) > 1e-12) return false;
        multiple[1].HasReading = false;
        if (TryFit(multiple, 2, 100, out _, out _)) return false;
        multiple[1].HasReading = true;
        multiple[1].RawValue = 2;
        var overflow = new[] { Point(0, 0), Point(1, 1.7e308), Point(2, -1.7e308) };
        return !TryFit(multiple, 2, 100, out _, out _) &&
               !TryFit(points, 2, 50, out _, out _) &&
               !TryFit([Point(0, 0), Point(1, 0)], 0, 100, out _, out _) &&
               !TryFit([Point(0, 0), Point(double.NaN, 1)], 0, 100, out _, out _) &&
               !TryFit(overflow, 0, double.MaxValue, out _, out _);
    }
}
