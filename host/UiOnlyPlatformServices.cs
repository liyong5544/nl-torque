using Nl.Torque.Acquisition;
using Nl.Torque.Devices;

// The actual shared app with every device transport disabled, without simulated measurements.
internal sealed class UiOnlyPlatformServices : IPlatformServices
{
    public string Name => "ui-only";
    public IAcquisitionAdapter CreateAcquisition() => new UnavailableAcquisitionAdapter("ui-only", "当前为界面预览，设备尚未启用。");
    public IScannerAdapter? CreateScanner() => null;
    public IReportPdfWriter CreateReportWriter() => new UnavailableReportPdfWriter();
    public IAlarmOutput CreateAlarmOutput() => new UnavailableAlarmOutput();
}
