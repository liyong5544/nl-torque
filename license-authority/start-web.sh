#!/bin/sh
set -eu
script_dir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
project_dir=$(CDPATH= cd -- "$script_dir/.." && pwd)
cd "$project_dir"
if command -v dotnet >/dev/null 2>&1; then
    torque_dotnet=$(command -v dotnet)
elif [ -x "$project_dir/.dotnet-sdk/dotnet" ]; then
    torque_dotnet="$project_dir/.dotnet-sdk/dotnet"
else
    echo '请先安装 .NET 10 SDK，再启动授权签发网页。' >&2
    exit 1
fi
exec "$torque_dotnet" run --project license-authority/LicenseAuthority.csproj -- serve "$@"
