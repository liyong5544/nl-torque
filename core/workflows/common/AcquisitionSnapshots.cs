using Nl.Torque.Acquisition;
using Nl.Torque.Services;

internal static class AcquisitionSnapshots
{
    internal static TestSampleSnapshot ForTest(AcquisitionSample sample)
    {
        if (sample.Values.Length != 6) throw new ArgumentException("采集样本必须包含六个通道。");
        var s = sample.Status;
        (s.Fx, s.Fy, s.Fz, s.Tx, s.Ty, s.Tz) = (sample.Values[0], sample.Values[1], sample.Values[2], sample.Values[3], sample.Values[4], sample.Values[5]);
        return ForTest(s);
    }
    internal static TestSampleSnapshot ForTest(AcquisitionStatus s) => new() {
        State = s.State, MainCycleUs = s.CycleUs, Ft6AReadyMask = s.ReadyMask,
        TimestampNs = s.TimestampNs, Ft6ASampleCount = s.SampleCount, Ft6ADroppedSamples = s.DroppedSamples,
        Fx=s.Fx, Fy=s.Fy, Fz=s.Fz, Tx=s.Tx, Ty=s.Ty, Tz=s.Tz, AngleDegrees=s.AngleDegrees
    };
}

