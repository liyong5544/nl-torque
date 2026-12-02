#!/usr/bin/env bash
set -euo pipefail
bundle_dir=$(cd -- "$(dirname -- "$0")" && pwd)
[[ -n ${DISPLAY:-} || -n ${WAYLAND_DISPLAY:-} ]] || { echo '请在图形桌面中运行；命令行可用 start.sh 启动后端。' >&2; exit 1; }
if [[ -z ${NL_V3_BROWSER:-} ]]; then
  for browser_name in chromium chromium-browser google-chrome xdg-open; do
    if command -v "$browser_name" >/dev/null 2>&1; then
      export NL_V3_BROWSER=$(command -v "$browser_name")
      break
    fi
  done
fi
[[ -n ${NL_V3_BROWSER:-} ]] || { echo '未找到浏览器，请使用带浏览器的桌面系统。' >&2; exit 1; }
exec "$bundle_dir/start.sh" --open-ui "$@"
