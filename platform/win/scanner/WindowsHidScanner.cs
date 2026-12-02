using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

// Windows Raw Input adapter derived from v2 BluetoothScanner. One explicit HID
// path is accepted; ordinary keyboard devices are never treated as the scanner.
internal sealed class WindowsHidScanner : IDisposable
{
    internal sealed record HidDevice(string Path, string Name)
    {
        public override string ToString() => Name;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct RawDevice { public nint Handle; public uint Type; }
    [DllImport("user32.dll", SetLastError = true)] private static extern uint GetRawInputDeviceList([Out] RawDevice[]? devices, ref uint count, uint size);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern uint CM_Get_DevNode_Registry_PropertyW(uint node, uint property, out uint type, byte[] buffer, ref uint size, uint flags);

    internal static HidDevice[] HidDevices()
    {
        uint count = 0;
        var size = (uint)Marshal.SizeOf<RawDevice>();
        if (GetRawInputDeviceList(null, ref count, size) == uint.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
        // A device may arrive between the size query and enumeration; retry on next refresh.
        var raw = new RawDevice[count];
        var found = GetRawInputDeviceList(raw, ref count, size);
        if (found == uint.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
        var result = new List<HidDevice>();
        foreach (var device in raw.Take((int)found).Where(d => d.Type == 1))
        {
            uint chars = 2048;
            var path = new StringBuilder((int)chars);
            if (GetRawInputDeviceInfo(device.Handle, 0x20000007, path, ref chars) == uint.MaxValue) continue;
            var parts = path.ToString().Split('#');
            if (parts.Length < 3) continue;
            var label = "HID 键盘输入设备";
            var id = parts[0].Replace("\\\\?\\", "") + "\\" + parts[1] + "\\" + parts[2];
            if (CM_Locate_DevNodeW(out var node, id, 0) == 0)
            {
                for (var i = 0; i < 8; i++)
                {
                    var nodeId = new StringBuilder(2048);
                    if (CM_Get_Device_IDW(node, nodeId, 2048, 0) != 0) break;
                    var currentId = nodeId.ToString();
                    // Stop at the physical USB device, never use a hub/PCI controller's name.
                    if (!currentId.StartsWith("HID\\", StringComparison.OrdinalIgnoreCase) &&
                        !currentId.StartsWith("USB\\VID_", StringComparison.OrdinalIgnoreCase)) break;
                    foreach (var property in new uint[] { 13, 1 }) // FriendlyName, then DeviceDesc
                    {
                        var bytes = new byte[2048]; uint length = (uint)bytes.Length;
                        if (CM_Get_DevNode_Registry_PropertyW(node, property, out _, bytes, ref length, 0) != 0 || length > bytes.Length) continue;
                        var name = Encoding.Unicode.GetString(bytes, 0, (int)length).TrimEnd('\0');
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        label = name; break;
                    }
                    if (currentId.StartsWith("USB\\VID_", StringComparison.OrdinalIgnoreCase) &&
                        !currentId.Split('\\')[1].Contains("&MI_", StringComparison.OrdinalIgnoreCase)) break;
                    if (CM_Get_Parent(out var parent, node, 0) != 0) break;
                    node = parent;
                }
            }
            result.Add(new HidDevice(path.ToString(), $"{label} · {parts[1]} · {parts[2]}"));
        }
        return result.OrderBy(d => d.Name).ToArray();
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint GetRawInputDeviceInfo(nint device, uint command, StringBuilder data, ref uint size);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern uint CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern uint CM_Get_Parent(out uint parent, uint node, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern uint CM_Get_Device_IDW(uint node, StringBuilder id, uint size, uint flags);

    [StructLayout(LayoutKind.Sequential)] private struct Registration { public ushort Page, Usage; public uint Flags; public nint Target; }
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)] private struct WindowClass { public uint Size, Style; public nint Procedure; public int ClsExtra, WndExtra; public nint Instance, Icon, Cursor, Background; public string? Menu; public string Name; public nint SmallIcon; }
    [StructLayout(LayoutKind.Sequential)] private struct Message { public nint Window; public uint Id; public nuint WParam; public nint LParam; public uint Time; public int X, Y; public uint Private; }
    private delegate nint WindowProcedure(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll", SetLastError=true)] private static extern bool RegisterRawInputDevices(Registration[] devices, uint count, uint size);
    [DllImport("user32.dll", SetLastError=true)] private static extern uint GetRawInputData(nint input, uint command, nint data, ref uint size, uint headerSize);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern int ToUnicode(uint key, uint scan, byte[] state, StringBuilder text, int size, uint flags);
    [DllImport("user32.dll", CharSet=CharSet.Unicode, SetLastError=true)] private static extern ushort RegisterClassExW(ref WindowClass cls);
    [DllImport("user32.dll", CharSet=CharSet.Unicode, SetLastError=true)] private static extern nint CreateWindowExW(uint ex, string cls, string name, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern nint DefWindowProcW(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern int GetMessageW(out Message msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message msg);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(ref Message msg);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll", SetLastError=true)] private static extern bool PostMessageW(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern bool UnregisterClassW(string name, nint instance);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
    private readonly object gate = new();
    private readonly byte[] keys = new byte[256];
    private readonly Queue<(long Id, string Text)> events = new();
    private readonly Thread thread;
    private readonly ManualResetEventSlim ready = new();
    private readonly System.Threading.Timer timer;
    private readonly WindowProcedure procedure;
    private readonly string className = "NlTorqueScanner_" + Guid.NewGuid().ToString("N");
    private string path = "", buffer = "";
    private long sequence;
    private nint window;
    private Exception? startupError;
    private bool disposed;
    internal WindowsHidScanner()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        procedure = OnMessage;
        timer = new System.Threading.Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
        thread = new Thread(Run) { IsBackground=true, Name="HID scanner" };
        thread.Start();
        if (!ready.Wait(TimeSpan.FromSeconds(5))) throw new InvalidOperationException("扫码枪服务启动超时。");
        if (startupError is not null) throw new InvalidOperationException("扫码枪服务启动失败。", startupError);
    }
    private void Run()
    {
        var instance = GetModuleHandleW(null);
        try
        {
            var cls = new WindowClass { Size=(uint)Marshal.SizeOf<WindowClass>(), Procedure=Marshal.GetFunctionPointerForDelegate(procedure), Instance=instance, Name=className };
            if (RegisterClassExW(ref cls)==0) throw new Win32Exception(Marshal.GetLastWin32Error());
            window=CreateWindowExW(0,className,"",0,0,0,0,0,0,0,instance,0);
            if (window==0) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (!RegisterRawInputDevices([new Registration { Page=1,Usage=6,Flags=0x100,Target=window }],1,(uint)Marshal.SizeOf<Registration>())) throw new Win32Exception(Marshal.GetLastWin32Error());
            ready.Set();
            while (GetMessageW(out var msg,0,0,0)>0) { TranslateMessage(ref msg); DispatchMessageW(ref msg); }
        }
        catch (Exception error) { startupError=error; ready.Set(); }
        finally { if(window!=0){RegisterRawInputDevices([new Registration{Page=1,Usage=6,Flags=1}],1,(uint)Marshal.SizeOf<Registration>());DestroyWindow(window);window=0;} UnregisterClassW(className,instance); }
    }
    internal void Select(string value)
    {
        lock(gate) { path=value; buffer=""; Array.Clear(keys); timer.Change(Timeout.Infinite,Timeout.Infinite); events.Clear(); }
    }
    internal (long Cursor, (long Id,string Text)[] Items) Read(long after)
    { lock(gate) return (sequence, events.Where(x=>x.Id>after).ToArray()); }
    internal event Action<string>? TextReceived;
    private void Flush()
    {
        string text;
        lock(gate) { text=buffer.Trim();buffer="";if(text.Length==0)return;events.Enqueue((++sequence,text));while(events.Count>100)events.Dequeue(); }
        try { TextReceived?.Invoke(text); } catch (Exception error) { Console.Error.WriteLine("扫码事件处理失败：" + error.Message); }
    }
    private nint OnMessage(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if(msg==0x10) { PostQuitMessage(0); return 0; }
        if(msg!=0xFF) return DefWindowProcW(hwnd,msg,wParam,lParam);
        uint size=0,header=(uint)(8+IntPtr.Size*2);
        if(GetRawInputData(lParam,0x10000003,0,ref size,header)==uint.MaxValue||size<header+16||size>4096)return 0;
        var data=Marshal.AllocHGlobal((int)size);
        try
        {
            if(GetRawInputData(lParam,0x10000003,data,ref size,header)!=size||Marshal.ReadInt32(data)!=1)return 0;
            var handle=Marshal.ReadIntPtr(data,8); uint chars=2048;var name=new StringBuilder((int)chars);
            if(GetRawInputDeviceInfo(handle,0x20000007,name,ref chars)==uint.MaxValue)return 0;
            lock(gate)
            {
                if(path.Length==0||!string.Equals(path,name.ToString(),StringComparison.OrdinalIgnoreCase))return 0;
                var offset=(int)header;var key=(ushort)Marshal.ReadInt16(data,offset+6);if(key>=256)return 0;
                var released=(Marshal.ReadInt16(data,offset+2)&1)!=0;keys[key]=released?(byte)0:(byte)128;if(released)return 0;
                if(key==13||key==9){timer.Change(250,Timeout.Infinite);return 0;}
                var text=new StringBuilder(16);var count=ToUnicode(key,(ushort)Marshal.ReadInt16(data,offset),keys,text,16,4);
                if(count>0){if(buffer.Length+count>128){buffer="";timer.Change(Timeout.Infinite,Timeout.Infinite);return 0;}buffer+=text.ToString();timer.Change(250,Timeout.Infinite);}
            }
        }
        finally { Marshal.FreeHGlobal(data); }
        return DefWindowProcW(hwnd,msg,wParam,lParam);
    }
    public void Dispose(){if(disposed)return;disposed=true;timer.Dispose();if(window!=0)PostMessageW(window,0x10,0,0);thread.Join(TimeSpan.FromSeconds(2));ready.Dispose();}
}
