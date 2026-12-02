public sealed record ScannerDevice(string Path, string Name);
public interface IScannerAdapter : IDisposable
{
    event Action<string>? TextReceived;
    ScannerDevice[] Devices();
    void Select(string path);
    (long Cursor, (long Id, string Text)[] Items) Read(long after);
}
