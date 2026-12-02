using System.IO.Ports;
using Nl.Torque.Devices;

namespace Nl.Torque.PlatformDevices;

public sealed class RaspberryPiAlarmOutput : IAlarmOutput
{
    public IReadOnlyList<string> AvailablePorts() => SerialPort.GetPortNames();

    public void Set(AlarmConnection connection, bool on)
    {
        using var port = new SerialPort(connection.Port, connection.Baud, Enum.Parse<Parity>(connection.Parity), connection.DataBits,
            connection.StopBits == "1.5" ? StopBits.OnePointFive : connection.StopBits == "2" ? StopBits.Two : StopBits.One)
            { ReadTimeout = 1000, WriteTimeout = 1000 };
        var frame = ModbusRelayProtocol.CreateFrame(connection, on);
        port.Open(); port.DiscardInBuffer(); port.Write(frame, 0, frame.Length);
        byte[] reply = new byte[8];
        for (int i = 0; i < 8; i++) reply[i] = (byte)port.ReadByte();
        if (!frame.SequenceEqual(reply)) throw new IOException("继电器应答不匹配，未确认输出状态。");
    }
}
