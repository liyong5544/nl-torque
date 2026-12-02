using Nl.Torque.Devices;
using Nl.Torque.PlatformDevices;
using Nl.Torque.Acquisition;

public sealed class RaspberryPiPlatformServices : IPlatformServices
{
    public string Name => "raspberry-pi-linux";
    public IAcquisitionAdapter CreateAcquisition()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("树莓派适配器需要 Linux。");
        return new UnavailableAcquisitionAdapter("raspberry-pi-unavailable", "树莓派采集设备接口尚未接入，不能启动采集或写入设备参数。");
    }
    public IScannerAdapter? CreateScanner() => null;
    public IReportPdfWriter CreateReportWriter() => new UnavailableReportPdfWriter();
    public IAlarmOutput CreateAlarmOutput() => new RaspberryPiAlarmOutput();
}
