$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$release = $PSScriptRoot
$root = $release
$data = Join-Path $root 'data'
$legacyRoot = if ((Split-Path -Leaf $release) -eq 'release') { Split-Path -Parent $release } else { Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'NL\TorqueV4' }
$eni = Join-Path $data 'config\win2-eni.xml'
if (!(Test-Path -LiteralPath $eni)) { $eni = Join-Path $legacyRoot 'data\config\win2-eni.xml' }
if (!(Test-Path -LiteralPath $eni)) { $eni = Join-Path $legacyRoot 'data-from-v3\config\win2-eni.xml' }
if (!(Test-Path -LiteralPath $eni)) { $eni = Join-Path $release 'configuration\default_eni.xml' }
$exe = Join-Path $release 'Nl.Torque.Backend.exe'
$url = 'http://127.0.0.1:18766/'
$log = Join-Path $root 'device-launch.log'

$windowHost = Join-Path $release 'windows-window\Nl.Torque.Window.exe'

$launchMutex = [Threading.Mutex]::new($false, 'Local\NL.Torque.V4.StationLauncher')
$ownsLaunch = $false
try {
    try { $ownsLaunch = $launchMutex.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $ownsLaunch = $true }
    if (!$ownsLaunch) { exit 0 }

    [void][IO.Directory]::CreateDirectory($root)
    if (!(Test-Path -LiteralPath $windowHost)) { throw 'V4 Windows UI package is missing.' }
    if (!(Test-Path -LiteralPath $exe) -or !(Test-Path -LiteralPath $eni -PathType Leaf)) {
        throw "V4 package or FT6A ENI configuration is missing: $eni"
    }

    $eniText = [IO.File]::ReadAllText($eni)
    if (!$eniText.Contains('ENI_INFO') -or !$eniText.Contains('FT6A')) {
        throw 'Win2 single-card FT6A ENI_INFO validation failed.'
    }

    if (Get-NetTCPConnection -LocalPort 18765 -State Listen -ErrorAction SilentlyContinue) {
        throw 'V3 is running. Close V3 normally before starting V4 to avoid sharing the acquisition card.'
    }
    $residual = Get-Process -Name 'Nl.Torque.Backend','Nl.Torque.Window' -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -eq $exe -or $_.Path -eq $windowHost }
    foreach ($process in $residual) {
        try { Stop-Process -InputObject $process }
        catch { if (!$process.HasExited) { throw } }
        if (!$process.WaitForExit(5000)) { throw "Previous V4 process did not exit: $($process.Id)" }
        Add-Content -LiteralPath $log -Value "$(Get-Date -Format o) Removed previous V4 process: $($process.Id)."
    }
    if (Get-NetTCPConnection -LocalPort 18766 -State Listen -ErrorAction SilentlyContinue) {
        throw 'Port 18766 is occupied by a different service.'
    }
    if (Get-CimInstance Win32_Process | Where-Object { $_.Name -match '^(Nl\.Torque\.Backend|NL\.Torque|ecat_server)\.exe$' }) {
        throw 'Another torque or EtherCAT process is running. Confirm the device is idle before starting V4.'
    }

    $env:NL_V4_LEGACY_ROOT = $legacyRoot
    $env:NL_V3_ROOT = $root
    $env:NL_V3_DATA_DIR = $data
    $env:NL_V4_LEGACY_USERS_DIR = Join-Path $legacyRoot 'accounts'
    $env:NL_V3_USERS_DIR = Join-Path $data 'accounts'
    $env:NL_V4_LEGACY_UPLOADS_DIR = Join-Path $legacyRoot 'uploads'
    $env:NL_V3_UPLOADS_DIR = Join-Path $data 'settings\images'
    $env:NL_V3_ENI_PATH = $eni

    $stdout = Join-Path $root 'backend-stdout.log'
    $stderr = Join-Path $root 'backend-stderr.log'
    $backend = Start-Process -FilePath $exe -ArgumentList '--station-backend' -WorkingDirectory $release -WindowStyle Hidden `
        -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru

    $ready = $false
    $needsAuthorization = $false
    for ($i = 0; $i -lt 60; $i++) {
        try {
            $status = Invoke-RestMethod -Uri ($url + 'api/v1/acquisition/status') -TimeoutSec 3
            $ready = $status.platform -eq 'windows' -and $status.state -eq 1 -and $status.ft6ReadyMask -eq 63
            $needsAuthorization = $status.platform -eq 'windows' -and $status.machineId -and $status.license -and
                (!$status.license.Authorized -or 'acquisition' -notin $status.license.Features)
        } catch { }
        if ($backend.HasExited) { throw "V4 backend exited ($($backend.ExitCode)); see $stderr" }
        if ($ready -or $needsAuthorization) { break }
        Start-Sleep -Seconds 1
    }
    if ($ready) {
        Add-Content -LiteralPath $log -Value "$(Get-Date -Format o) V4 started; EtherCAT OP, FT6A ready mask $($status.ft6ReadyMask)."
    } elseif ($needsAuthorization) {
        Add-Content -LiteralPath $log -Value "$(Get-Date -Format o) V4 requires acquisition authorization: $($status.license.Reason)"
    } else {
        throw "V4 did not reach EtherCAT OP with six FT6A channels ready; see $stderr"
    }
    $window = Start-Process -FilePath $windowHost -ArgumentList $backend.Id -PassThru
    $window.WaitForExit()
    if ($window.ExitCode -ne 0) { throw "V4 window exited ($($window.ExitCode))." }
} catch {
    try { Add-Content -LiteralPath $log -Value "$(Get-Date -Format o) V4 launch failed: $($_.Exception.Message)" } catch {}
    try {
        Add-Type -AssemblyName System.Windows.Forms
        [void][System.Windows.Forms.MessageBox]::Show($_.Exception.Message, 'NL Torque V4 launch failed', 'OK', 'Warning')
    } catch { }
    exit 1
} finally {
    if ($ownsLaunch) { $launchMutex.ReleaseMutex() }
    $launchMutex.Dispose()
}
