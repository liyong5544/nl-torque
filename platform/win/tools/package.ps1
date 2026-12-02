param([string]$OutputDirectory = "", [string]$Dotnet = "dotnet", [switch]$CreateDesktopShortcut, [string]$OfflineFeed, [switch]$Zip)
$ErrorActionPreference = "Stop"
if (-not [Environment]::Is64BitProcess -or $env:OS -ne "Windows_NT") { throw "Run this build in 64-bit Windows PowerShell." }
$root = (Resolve-Path (Join-Path $PSScriptRoot "../../..")).Path
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $root ("build/packages/" + (Get-Date -Format "yyyyMMdd-HHmmss-fff")) }
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path $OutputDirectory) { throw "Output already exists: $OutputDirectory" }
function Invoke-Checked([string]$Exe, [string[]]$Arguments) {
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Exe failed: $LASTEXITCODE" }
}
# Fail before building when required developer tools are unavailable.
foreach ($tool in @($Dotnet, "cmake")) {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { throw "Missing build tool: $tool. See platform/win/README.md." }
}
$restoreOptions = @()
if ($OfflineFeed) {
    $feedPath = (Resolve-Path -LiteralPath $OfflineFeed).Path
    $restoreOptions = @("--source", $feedPath, "-p:NuGetAudit=false")
}
Invoke-Checked $Dotnet @("--version")
# Build only production sources against the bundled vendor import library.
$native = Join-Path $root "build/native/native-win"
Invoke-Checked "cmake" @("-S", "$root/platform/win/torque/native", "-B", $native, "-A", "x64", "-DNL_BUILD_WINDOWS_DRIVER=ON", "-DBUILD_TESTING=OFF")
Invoke-Checked "cmake" @("--build", $native, "--config", "Release")
$dll = Join-Path $native "Release/nl_acquisition.dll"
if (-not (Test-Path $dll)) { throw "Native build did not produce $dll" }
$launcher = Join-Path $native "Release/NL Torque V4.exe"
if (-not (Test-Path $launcher)) { throw "Native build did not produce $launcher" }
Invoke-Checked $Dotnet (@("publish", "$root/host/Nl.Torque.Backend.csproj", "-c", "Release", "-r", "win-x64", "--self-contained", "true", "-o", $OutputDirectory, "--artifacts-path", "$root/build/dotnet", "-p:NlAcquisitionDllPath=$dll", "-p:PublishTrimmed=false", "-p:DebugType=None") + $restoreOptions)
# Keep the WPF report process and its desktop runtime together at the path used by WindowsReportPdfWriter.
$reports = Join-Path $OutputDirectory "windows-reports"
Invoke-Checked $Dotnet (@("publish", "$root/platform/win/reports/Nl.Torque.WindowsReports.csproj", "-c", "Release", "-r", "win-x64", "--self-contained", "true", "-o", $reports, "--artifacts-path", "$root/build/dotnet", "-p:PublishTrimmed=false", "-p:PublishSingleFile=false", "-p:DebugType=None") + $restoreOptions)
$window = Join-Path $OutputDirectory "windows-window"
Invoke-Checked $Dotnet (@("publish", "$root/platform/win/window/Nl.Torque.Window.csproj", "-c", "Release", "-r", "win-x64", "--self-contained", "true", "-o", $window, "--artifacts-path", "$root/build/dotnet", "-p:DebugType=None") + $restoreOptions)
Copy-Item -LiteralPath $launcher -Destination $OutputDirectory
Copy-Item -LiteralPath "$PSScriptRoot/launch-v4-device.ps1" -Destination (Join-Path $OutputDirectory "Launch-Device.ps1")
$required = @(
    "NL Torque V4.exe", "Launch-Device.ps1",
    "windows-window/Nl.Torque.Window.exe", "windows-window/WebView2Loader.dll",
    "Nl.Torque.Backend.exe", "Nl.Torque.Windows.dll", "coreclr.dll", "web/index.html", "web/app.js", "web/styles.css", "web/company-logo.ico", "configuration/default_eni.xml",
    "platforms/windows/native/nl_acquisition.dll", "platforms/windows/native/pci_zecm.dll",
    "windows-reports/Nl.Torque.WindowsReports.exe", "windows-reports/Nl.Torque.WindowsReports.dll",
    "windows-reports/Nl.Torque.WindowsReports.deps.json", "windows-reports/Nl.Torque.WindowsReports.runtimeconfig.json",
    "windows-reports/Nl.Torque.Core.dll", "windows-reports/coreclr.dll", "windows-reports/hostfxr.dll", "windows-reports/hostpolicy.dll",
    "windows-reports/PresentationCore.dll", "windows-reports/PresentationFramework.dll", "windows-reports/WindowsBase.dll",
    "windows-reports/wpfgfx_cor3.dll"
)
foreach ($file in $required) {
    if (-not (Test-Path (Join-Path $OutputDirectory $file))) { throw "Incomplete package: $file" }
}
# Portable packages also expose the complete data tree before first launch.
foreach ($name in @('settings/images', 'accounts', 'curve', '扭矩工具', '点检')) {
    [void][IO.Directory]::CreateDirectory((Join-Path $OutputDirectory "data/$name"))
}
Copy-Item "$root/web/assets/tools/*.png" (Join-Path $OutputDirectory 'data/settings/images')
Copy-Item "$PSScriptRoot/check-native.ps1" $OutputDirectory
# Checks the native export table and vendor dependencies, without starting hardware.
Invoke-Checked "powershell" @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "$OutputDirectory/check-native.ps1")
Get-ChildItem $OutputDirectory -File -Recurse | ForEach-Object {
    [PSCustomObject]@{ Path = $_.FullName.Substring($OutputDirectory.Length).TrimStart([char[]]'\/'); SHA256 = (Get-FileHash $_.FullName -Algorithm SHA256).Hash }
} | ConvertTo-Json | Set-Content (Join-Path $OutputDirectory "manifest.json") -Encoding UTF8
if ($Zip) {
    $archive = "$OutputDirectory.zip"
    if (Test-Path $archive) { throw "ZIP already exists: $archive" }
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zipArchive = [IO.Compression.ZipFile]::Open($archive, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in Get-ChildItem -LiteralPath $OutputDirectory -File -Recurse) {
            $entry = $file.FullName.Substring($OutputDirectory.Length).TrimStart([char[]]'\/').Replace('\','/')
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zipArchive, $file.FullName, $entry)
        }
    } finally { $zipArchive.Dispose() }
    Get-FileHash -LiteralPath $archive
}
Write-Host "Package ready: $OutputDirectory (hardware not started)"

if ($CreateDesktopShortcut) {
    $desktop = [Environment]::GetFolderPath("DesktopDirectory")
    if (-not $desktop -or -not (Test-Path $desktop)) { throw "Desktop directory unavailable; package remains at $OutputDirectory" }
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut((Join-Path $desktop "NL Torque V4.lnk"))
    $shortcut.TargetPath = Join-Path $OutputDirectory "NL Torque V4.exe"
    $shortcut.WorkingDirectory = $OutputDirectory
    $shortcut.Description = "NL Torque V4"
    $shortcut.Save()
    if (-not (Test-Path (Join-Path $desktop "NL Torque V4.lnk"))) { throw "Desktop shortcut was not created" }
    Write-Host "Desktop shortcut ready: NL Torque V4"
}
