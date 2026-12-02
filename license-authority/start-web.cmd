@echo off
setlocal
cd /d "%~dp0.."
where dotnet >nul 2>&1
if not errorlevel 1 (
    dotnet run --project license-authority/LicenseAuthority.csproj -- serve %*
) else if exist ".dotnet-sdk\dotnet.exe" (
    ".dotnet-sdk\dotnet.exe" run --project license-authority/LicenseAuthority.csproj -- serve %*
) else (
    echo Please install .NET 10 SDK first.
    pause
    exit /b 1
)
