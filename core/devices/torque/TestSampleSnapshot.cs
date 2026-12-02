namespace Nl.Torque.Services;

public struct TestSampleSnapshot
{
    public int State;
    public int DriverError;
    public int VendorError;
    public uint MainCycleUs;
    public uint Enc4AReadyMask;
    public uint Ft6AReadyMask;
    public ulong TimestampNs;
    public ulong Ft6ASampleCount;
    public ulong Ft6ADroppedSamples;
    public uint Ft6ACycleCounter;
    public double Fx;
    public double Fy;
    public double Fz;
    public double Tx;
    public double Ty;
    public double Tz;
    // Encoder reading captured at the same acquisition timestamp as the torque sample.
    public double? AngleDegrees;

    public double Channel(int index) => index switch
    {
        0 => Fx, 1 => Fy, 2 => Fz, 3 => Tx, 4 => Ty, 5 => Tz,
        _ => 0
    };
}

