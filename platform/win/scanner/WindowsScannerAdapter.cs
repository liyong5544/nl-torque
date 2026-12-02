internal sealed class WindowsScannerAdapter : IScannerAdapter
{
    private readonly WindowsHidScanner scanner = new();
    public event Action<string>? TextReceived { add => scanner.TextReceived += value; remove => scanner.TextReceived -= value; }
    public ScannerDevice[] Devices() => WindowsHidScanner.HidDevices().Select(d => new ScannerDevice(d.Path, d.Name)).ToArray();
    public void Select(string path) => scanner.Select(path);
    public (long Cursor, (long Id, string Text)[] Items) Read(long after) => scanner.Read(after);
    public void Dispose() => scanner.Dispose();
}
