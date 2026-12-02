using System.Runtime.InteropServices;
using Nl.Torque.Licensing;

internal static class ZlgMachineIdentity
{
    // AcquisitionService opens AL0, channel 0. Match that alias, never enumeration order.
    internal static string? Read(uint boardAlias)
    {
        var buffer = Marshal.AllocHGlobal(124);
        try
        {
            if (DriverGetInfo(buffer) != 0) return null;
            var count = Marshal.ReadInt32(buffer, 64);
            for (uint index = 0; index < count; index++)
            {
                if (DriverEnumBoard(index, buffer) != 0) return null;
                if (unchecked((uint)Marshal.ReadInt32(buffer, 96)) != boardAlias) continue;
                var serial = Marshal.PtrToStringAnsi(IntPtr.Add(buffer, 64), 32)!.Split('\0')[0];
                return MachineIdentity.FromSerialNumber(serial);
            }
            return null;
        }
        catch (Exception error) when (error is DllNotFoundException or BadImageFormatException
            or EntryPointNotFoundException or ArgumentException)
        {
            return null;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [DllImport("pci_zecm", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int DriverGetInfo(IntPtr info);

    [DllImport("pci_zecm", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int DriverEnumBoard(uint index, IntPtr info);
}
