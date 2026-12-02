namespace Nl.Torque.Devices;

// Protocol arithmetic only: no port access and no business alarm state.
public static class ModbusRelayProtocol
{
    public static byte[] CreateFrame(AlarmConnection connection, bool on)
    {
        byte[] frame = [(byte)connection.Address, 5, 0, (byte)(connection.Channel - 1),
            (on == connection.Energize) ? (byte)255 : (byte)0, 0, 0, 0];
        ushort crc = 0xffff;
        foreach (byte b in frame.Take(6))
        {
            crc ^= b;
            for (int i = 0; i < 8; i++) crc = (ushort)((crc & 1) != 0 ? (crc >> 1) ^ 0xa001 : crc >> 1);
        }
        frame[6] = (byte)crc; frame[7] = (byte)(crc >> 8);
        return frame;
    }
}
