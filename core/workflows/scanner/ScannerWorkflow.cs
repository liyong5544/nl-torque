using System.Text.Json;
using Nl.Torque.Services;

public sealed class ScannerWorkflow(IScannerAdapter? scanner, string storePath, string selectedPath,
    bool enabled, string enabledFile, string deviceFile)
{
    private string selected = selectedPath;
    private bool active = enabled;
    public object Status()
    {
        var devices = scanner?.Devices() ?? [];
        var selectedDevice = devices.FirstOrDefault(d => string.Equals(d.Path, selected, StringComparison.OrdinalIgnoreCase));
        var status = !active ? "disabled" : scanner is null ? "unavailable" : selected.Length == 0 ? "unselected" : selectedDevice is null ? "disconnected" : "connected";
        return new { status, enabled = active, selected, devices = devices.Select(d => new { path = d.Path, name = d.Name }) };
    }
    public object Events(long after)
    {
        if (scanner is null) return new { cursor = 0, events = Array.Empty<object>() };
        var result = scanner.Read(after);
        return new { cursor = result.Cursor, events = result.Items.Select(e => new { id = e.Id, text = e.Text }) };
    }
    public void SetEnabled(bool value, Action authorize)
    {
        authorize();
        if (scanner is null) throw new InvalidOperationException("本平台不支持独立 HID 接收器。");
        Directory.CreateDirectory(storePath);
        var temp = enabledFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temp, JsonSerializer.Serialize(value)); File.Move(temp, enabledFile, true); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        scanner.Select(value ? selected : ""); active = value;
    }
    public void SelectDevice(string path, Action authorize)
    {
        authorize();
        if (scanner is null) throw new InvalidOperationException("本平台暂不支持独立 HID 接收器。");
        var device = scanner.Devices().FirstOrDefault(d => string.Equals(d.Path, path, StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException("接收器未连接，请刷新设备列表。");
        Directory.CreateDirectory(storePath);
        var temp = deviceFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temp, device.Path); File.Move(temp, deviceFile, true); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        selected = device.Path; scanner.Select(active ? selected : "");
    }
    public object ResolveTool(string serial, string purpose)
    {
        if (string.IsNullOrWhiteSpace(serial) || serial.Length > 128 || purpose is not ("home" or "test" or "inspection")) throw new ArgumentException("扫码内容或目标业务无效。");
        var store = new ToolStore(storePath, () => throw new UnauthorizedAccessException());
        store.Initialize();
        var matches = store.LoadTools().Where(t => string.Equals(t.SerialNumber.Trim(), serial.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0) throw new ArgumentException($"找不到序列号为“{serial}”的工具。");
        if (matches.Length != 1) throw new ArgumentException($"序列号“{serial}”对应多个工具，请在工具管理中检查。");
        var tool = matches[0];
        if (purpose == "inspection" && (tool.IsPulseTool || !tool.InspectionEnabled)) throw new ArgumentException($"工具“{tool.Name}”未设置参与点检，请在工具管理中设置。");
        if (tool.IsPulseTool) throw new ArgumentException("该油压脉冲工具已归档。");
        return new { id = tool.Id, name = tool.Name, serial = tool.SerialNumber, type = tool.Type, inspectionEnabled = tool.InspectionEnabled };
    }
}
