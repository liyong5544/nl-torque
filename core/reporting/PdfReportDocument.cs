using Nl.Torque.Models;

public sealed record PdfReportDocument(string Category, string Unit, ToolRecord Tool,
    TorqueSensorProfile? Sensor, IReadOnlyList<TestRecord> Records);
