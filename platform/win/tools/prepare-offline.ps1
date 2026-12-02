param([string]$Dotnet = "dotnet", [switch]$SkipBuildToolsLayout)
$ErrorActionPreference = "Stop"
if ($env:OS -ne "Windows_NT") { throw "Run offline preparation on a connected Windows build machine." }
$root = (Resolve-Path "$PSScriptRoot/../../..").Path
$offline = Join-Path $root "platform/win/offline"
$installers = Join-Path $offline "installers"
$feed = Join-Path $offline "nuget"
New-Item -ItemType Directory -Force $installers, $feed | Out-Null
$cache = Join-Path $root "build/offline-cache"
foreach ($project in @("host/Nl.Torque.Backend.csproj", "platform/win/reports/Nl.Torque.WindowsReports.csproj", "platform/win/window/Nl.Torque.Window.csproj")) {
    & $Dotnet restore (Join-Path $root $project) -p:RuntimeIdentifier=win-x64 --source https://api.nuget.org/v3/index.json --packages $cache -p:SelfContained=true
    if ($LASTEXITCODE -ne 0) { throw "Restore failed: $project" }
}
Get-ChildItem -LiteralPath $cache -Filter *.nupkg -File -Recurse | Copy-Item -Destination $feed -Force
if (!$SkipBuildToolsLayout) {
    $bootstrap = Join-Path $installers "vs_buildtools.exe"
    Invoke-WebRequest https://aka.ms/vs/17/release/vs_buildtools.exe -OutFile $bootstrap -UseBasicParsing
    if ((Get-AuthenticodeSignature $bootstrap).Status -ne 'Valid') { throw "Invalid Build Tools signature." }
    $layout = Join-Path $offline "vs2022-layout"
    $layoutArguments = @("--layout", "`"$layout`"", "--lang", "en-US", "--add", "Microsoft.VisualStudio.Workload.VCTools",
        "--includeRecommended", "--add", "Microsoft.VisualStudio.Component.VC.CMake.Project", "--quiet", "--wait", "--norestart")
    $process = Start-Process $bootstrap -ArgumentList $layoutArguments -Wait -PassThru
    if ($process.ExitCode -notin @(0,3010)) { throw "Build Tools layout failed: $($process.ExitCode)" }
}
