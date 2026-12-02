#!/bin/sh
set -eu

project_root=$(CDPATH='' cd "$(dirname "$0")/../.." && pwd)
cd "$project_root"

if [ -n "${TORQUE_DOTNET:-}" ]; then
    dotnet_cmd=$TORQUE_DOTNET
elif [ -x "$project_root/.dotnet-sdk/dotnet" ]; then
    dotnet_cmd=$project_root/.dotnet-sdk/dotnet
else
    dotnet_cmd=dotnet
fi

exec "$dotnet_cmd" run --project host/Nl.Torque.Backend.csproj -- --ui-only --open-ui
