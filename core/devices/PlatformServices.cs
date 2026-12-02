using Nl.Torque.Devices;
using Nl.Torque.Acquisition;

// The platform entry point supplies implementations; shared business never loads a vendor SDK.
public interface IPlatformServices
{
    string Name { get; }
    IAcquisitionAdapter CreateAcquisition();
    IScannerAdapter? CreateScanner();
    IReportPdfWriter CreateReportWriter();
    IAlarmOutput CreateAlarmOutput();
}

public sealed class UnavailablePlatformServices : IPlatformServices
{
    public string Name => "unsupported";
    public IAcquisitionAdapter CreateAcquisition() => new UnavailableAcquisitionAdapter();
    public IScannerAdapter? CreateScanner() => null;
    public IReportPdfWriter CreateReportWriter() => new UnavailableReportPdfWriter();
    public IAlarmOutput CreateAlarmOutput() => new UnavailableAlarmOutput();
}
