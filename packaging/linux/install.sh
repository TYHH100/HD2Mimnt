#!/usr/bin/env bash
# 把 HD2Mimnt 注册到当前用户的应用菜单与 nxm:// 协议处理器（无需 root）。
# 用法：在解压后的 Linux 发布包根目录执行 ./install.sh
set -euo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
APP_EXEC="${SCRIPT_DIR}/HD2Mimnt.UI"
if [ ! -x "$APP_EXEC" ]; then
  echo "未找到可执行的 HD2Mimnt.UI：$APP_EXEC" >&2
  echo "请在解压后的 Linux 发布包根目录运行本脚本（必要时先 chmod +x HD2Mimnt.UI）。" >&2
  exit 1
fi

DATA_HOME="${XDG_DATA_HOME:-$HOME/.local/share}"
APPS_DIR="${DATA_HOME}/applications"
ICON_BASE="${DATA_HOME}/icons/hicolor"
DESKTOP_FILE="${APPS_DIR}/hd2mimnt.desktop"
TEMPLATE="${SCRIPT_DIR}/hd2mimnt.desktop.in"

if [ ! -f "$TEMPLATE" ]; then
  echo "缺少桌面入口模板：$TEMPLATE" >&2
  exit 1
fi

mkdir -p "$APPS_DIR" "${ICON_BASE}/scalable/apps"

quote_exec() {
  local value="$1"
  value="${value//\\/\\\\}"
  value="${value//\"/\\\"}"
  value="${value//\$/\\\$}"
  value="${value//\`/\\\`}"
  printf '"%s"' "$value"
}

ESCAPE_EXEC="$(quote_exec "$APP_EXEC") %u"
SED_ESCAPE="$(printf '%s' "$ESCAPE_EXEC" | sed -e 's/[\\&|]/\\&/g')"
sed "s|@APP_EXEC@|${SED_ESCAPE}|g" "$TEMPLATE" > "$DESKTOP_FILE"
chmod 644 "$DESKTOP_FILE"

if [ -f "${SCRIPT_DIR}/icons/hd2mimnt.svg" ]; then
  install -m 644 "${SCRIPT_DIR}/icons/hd2mimnt.svg" "${ICON_BASE}/scalable/apps/hd2mimnt.svg"
fi
for size in 16 32 48 128 256; do
  source_icon="${SCRIPT_DIR}/icons/hicolor/${size}x${size}/apps/hd2mimnt.png"
  if [ -f "$source_icon" ]; then
    mkdir -p "${ICON_BASE}/${size}x${size}/apps"
    install -m 644 "$source_icon" "${ICON_BASE}/${size}x${size}/apps/hd2mimnt.png"
  fi
done

if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database "$APPS_DIR" >/dev/null 2>&1 || true
fi
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
  gtk-update-icon-cache -f -t "${DATA_HOME}/icons/hicolor" >/dev/null 2>&1 || true
fi
if command -v xdg-mime >/dev/null 2>&1; then
  current_default="$(xdg-mime query default x-scheme-handler/nxm 2>/dev/null || true)"
  case "$current_default" in
    ""|*hd2mimnt.desktop)
      xdg-mime default hd2mimnt.desktop x-scheme-handler/nxm || true
      ;;
    *)
      echo "已保留现有 nxm:// 处理器：${current_default}（可在桌面默认应用设置中改为 HD2Mimnt）"
      ;;
  esac
fi

echo "已安装 HD2Mimnt 桌面入口：${DESKTOP_FILE}"
echo "程序位置：${APP_EXEC}"
