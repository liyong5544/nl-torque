#!/usr/bin/env bash
set -euo pipefail
platform_dir=$(cd -- "$(dirname -- "$0")" && pwd)
project_root=$(cd -- "$platform_dir/../.." && pwd)
target_runtime=${1:-linux-arm64}
case "$target_runtime" in linux-arm64|linux-x64) ;; *) echo '支持 linux-arm64（树莓派）或 linux-x64（Ubuntu PC）。' >&2; exit 1 ;; esac
package_path=${2:-$project_root/build/packages/nl-torque-ui-$target_runtime.tar.gz}
[[ ! -e "$package_path" ]] || { echo "输出已存在，不覆盖：$package_path" >&2; exit 1; }
if [[ -n ${TORQUE_DOTNET:-} ]]; then dotnet_cmd=$TORQUE_DOTNET
elif [[ -x "$project_root/.dotnet-sdk/dotnet" ]]; then dotnet_cmd=$project_root/.dotnet-sdk/dotnet
else dotnet_cmd=$(command -v dotnet); fi
work_dir=$(mktemp -d "${TMPDIR:-/tmp}/nl-torque-ui.XXXXXX")
trap 'rm -rf -- "$work_dir"' EXIT
bundle="$work_dir/nl-torque-ui-$target_runtime"
mkdir -p "$bundle/app"
export DOTNET_CLI_HOME=${DOTNET_CLI_HOME:-$project_root/.dotnet-state}
export NUGET_PACKAGES=${NUGET_PACKAGES:-$project_root/.nuget/packages}
"$dotnet_cmd" publish "$project_root/host/Nl.Torque.Backend.csproj" -c Release -r "$target_runtime"   --self-contained true --artifacts-path "$work_dir/artifacts" -o "$bundle/app"   -p:PublishSingleFile=false -p:PublishTrimmed=false -p:NuGetAudit=false -p:DebugType=None --nologo
cp "$platform_dir/portable/start.sh" "$bundle/start.sh"
cp "$platform_dir/portable/open-ui.sh" "$bundle/open-ui.sh"
cp "$platform_dir/portable/README.txt" "$bundle/README.txt"
printf '%s\n' "$target_runtime" > "$bundle/runtime.txt"
chmod +x "$bundle/start.sh" "$bundle/open-ui.sh" "$bundle/app/Nl.Torque.Backend"
# Confirm this is the shared UI and the runtime really is bundled.
cmp "$project_root/web/index.html" "$bundle/app/web/index.html"
[[ -f "$bundle/app/libhostfxr.so" && -f "$bundle/app/libcoreclr.so" && -f "$bundle/app/Nl.Torque.RaspberryPi.dll" ]]
[[ ! -e "$bundle/app/Nl.Torque.Windows.dll" && ! -d "$bundle/app/platforms/windows" ]]
mkdir -p "$(dirname -- "$package_path")"
tar -czf "$work_dir/package.tar.gz" -C "$work_dir" "nl-torque-ui-$target_runtime"
# Publish without overwriting an existing destination.
cp -n "$work_dir/package.tar.gz" "$package_path"
printf '已生成共用界面运行包：%s\n' "$package_path"
