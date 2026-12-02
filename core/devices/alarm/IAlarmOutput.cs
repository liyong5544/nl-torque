namespace Nl.Torque.Devices;

public enum AlarmParity { None, Odd, Even, Mark, Space }

public sealed record AlarmConnection(string Port, int Baud, int DataBits,
    string Parity, string StopBits, int Address, int Channel, bool Energize);

// Platform implementation owns opening the port and verifying the relay acknowledgement.
public interface IAlarmOutput
{
    IReadOnlyList<string> AvailablePorts() => [];
    void Set(AlarmConnection connection, bool on);
}

public sealed class UnavailableAlarmOutput : IAlarmOutput
{
    public void Set(AlarmConnection connection, bool on) =>
        throw new PlatformNotSupportedException("当前平台未提供报警灯输出接口。");
}
