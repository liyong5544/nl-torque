internal sealed class TestStartRequest
{
    public long RecordId { get; set; }
    public double PeakSensitivity { get; set; } = .05;
    public string? MeasurementMode { get; set; }
    public long Id { get; set; }
    public string Mode { get; set; } = "";
    public string? Unit { get; set; }
}

internal sealed class SensorDeleteRequest
{
    public int Channel { get; set; } = -1;
}

internal sealed class ToolDeleteRequest
{
    public bool DeleteRelatedRecords { get; set; }
    public long Id { get; set; }
}

internal sealed class ScannerSelectRequest { public string Path { get; set; } = ""; }

internal sealed class InspectionStartRequest { public long Id { get; set; } public double PeakSensitivity { get; set; } = .05; public string? Unit { get; set; } }

internal sealed class JudgementUnitRequest { public string? Unit { get; set; } }

