$ErrorActionPreference = "Stop"
if (-not [Environment]::Is64BitProcess) { throw "Run with 64-bit PowerShell" }
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class NativeProbe {
 [DllImport("kernel32", CharSet=CharSet.Unicode, SetLastError=true)] public static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);
 [DllImport("kernel32", CharSet=CharSet.Ansi, ExactSpelling=true, SetLastError=true)] public static extern IntPtr GetProcAddress(IntPtr module, string name);
 [DllImport("kernel32")] public static extern bool FreeLibrary(IntPtr module);
}
'@
$path = Join-Path $PSScriptRoot "platforms/windows/native/nl_acquisition.dll"
$module = [NativeProbe]::LoadLibraryEx($path, [IntPtr]::Zero, 0x1100)
if ($module -eq [IntPtr]::Zero) { throw "Native DLL/dependency load failed. Win32 error: $([Runtime.InteropServices.Marshal]::GetLastWin32Error())" }
try {
 foreach ($symbol in @("nl_acquisition_save_eeprom", "nl_acquisition_set_ft6a_structural", "nl_acquisition_read_calibration_input", "nl_acquisition_request_preop", "nl_acquisition_prepare", "nl_acquisition_get_diagnostics", "nl_acquisition_enter_op", "nl_acquisition_create", "nl_acquisition_open", "nl_acquisition_open_configured", "nl_acquisition_poll", "nl_acquisition_get_snapshot", "nl_acquisition_read_ft6a", "nl_acquisition_configure_ft6a", "nl_acquisition_close", "nl_acquisition_destroy")) {
  if ([NativeProbe]::GetProcAddress($module, $symbol) -eq [IntPtr]::Zero) { throw "Missing export: $symbol" }
 }
 Write-Host "PASS native exports and dependencies; hardware not started."
} finally { [void][NativeProbe]::FreeLibrary($module) }
