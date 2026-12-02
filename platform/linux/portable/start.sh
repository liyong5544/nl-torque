#!/usr/bin/env bash
set -euo pipefail
bundle_dir=$(cd -- "$(dirname -- "$0")" && pwd)
[[ $(uname -s) == Linux ]] || { echo '此运行包需要 Linux 桌面系统。' >&2; exit 1; }
IFS= read -r target_runtime < "$bundle_dir/runtime.txt"
case "$target_runtime:$(uname -m)" in
  linux-arm64:aarch64|linux-arm64:arm64|linux-x64:x86_64) ;;
  *) echo "运行包与本机架构不匹配：$target_runtime / $(uname -m)" >&2; exit 1 ;;
esac
[[ -x "$bundle_dir/app/Nl.Torque.Backend" && -f "$bundle_dir/app/web/index.html" ]] || { echo '运行包不完整，请重新解压。' >&2; exit 1; }
state_root=${NL_V3_HOME:-${XDG_DATA_HOME:-$HOME/.local/share}/NL/TorqueV3}
mkdir -p "$state_root"
state_root=$(cd -- "$state_root" && pwd)
export NL_V3_DATA_DIR=${NL_V3_DATA_DIR:-$state_root/data}
export NL_V4_LEGACY_USERS_DIR=${NL_V3_USERS_DIR:-$state_root/accounts}
export NL_V3_USERS_DIR=$NL_V3_DATA_DIR/accounts
export NL_V3_ROOT=${NL_V3_ROOT:-$state_root}
export NL_V4_LEGACY_UPLOADS_DIR=${NL_V3_UPLOADS_DIR:-$state_root/tool-uploads}
export NL_V3_UPLOADS_DIR=$NL_V3_DATA_DIR/uploads
export NL_V3_BROWSER_PROFILE=${NL_V3_BROWSER_PROFILE:-$state_root/browser}
printf '界面预览：http://127.0.0.1:18766/\n本机数据目录：%s\n设备未启用，不产生测量记录。\n' "$state_root"
cd -- "$bundle_dir/app"
exec ./Nl.Torque.Backend --ui-only "$@"
