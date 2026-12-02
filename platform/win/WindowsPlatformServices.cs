using Nl.Torque.Devices;
using Nl.Torque.PlatformDevices;
using System.Runtime.InteropServices;
using Nl.Torque.Acquisition;
using Nl.Torque.Services;

public sealed class WindowsPlatformServices : IPlatformServices
{
    static WindowsPlatformServices()
    {
        NativeLibrary.SetDllImportResolver(typeof(AcquisitionService).Assembly, (name, assembly, searchPath) =>
        {
            if (name is not ("nl_acquisition" or "pci_zecm")) return IntPtr.Zero;
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new PlatformNotSupportedException("EtherCAT 采集适配器需要 Windows x64。");
            var path = Path.Combine(AppContext.BaseDirectory, "platforms", "windows", "native", name + ".dll");
            return NativeLibrary.Load(path, assembly, DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.SafeDirectories);
        });
    }

    public string Name => "windows";
    public IAcquisitionAdapter CreateAcquisition()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows 适配器只能在 Windows 上运行。");
        return new WindowsTorqueAcquisitionAdapter();
    }
    public IScannerAdapter CreateScanner() => new WindowsScannerAdapter();
    public IReportPdfWriter CreateReportWriter() => new WindowsReportPdfWriter();
    public IAlarmOutput CreateAlarmOutput() => new WindowsAlarmOutput();
}
