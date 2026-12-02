namespace Nl.Torque.SignalProcessing;

public readonly record struct PeakResult(double Value, long SampleIndex, bool Confirmed, string? FailureReason = null);
