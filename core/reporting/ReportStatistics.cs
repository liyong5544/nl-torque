namespace Nl.Torque.Services;

public sealed record ReportStatistics(double Minimum, double Maximum, double Average,
    double StandardDeviation, double? Cm, double? Cmk, int PassedCount);
