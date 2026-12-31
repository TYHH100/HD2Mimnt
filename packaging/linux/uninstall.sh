#!/usr/bin/env bash
# 移除当前用户的 HD2Mimnt 桌面入口与图标（不删除发布目录）。
set -euo pipefail

DATA_HOME="${XDG_DATA_HOME:-$HOME/.local/share}"
ICON_BASE="${DATA_HOME}/icons/hicolor"

rm -f "${DATA_HOME}/applications/hd2mimnt.desktop"
rm -f "${ICON_BASE}/scalable/apps/hd2mimnt.svg"
for size in 16 32 48 128 256; do
  rm -f "${ICON_BASE}/${size}x${size}/apps/hd2mimnt.png"
done

if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database "${DATA_HOME}/applications" >/dev/null 2>&1 || true
fi
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
  gtk-update-icon-cache -f -t "${ICON_BASE}" >/dev/null 2>&1 || true
fi

# 清理本应用安装时写入的 nxm:// 默认处理器，避免卸载后 mimeapps.list 留下悬空条目。
# 仅删除值完全等于 hd2mimnt.desktop 的行；指向其它处理器的关联保持不动。
clean_mimeapps() {
  local file="$1"
  [ -f "$file" ] || return 0
  sed -i -E '/^x-scheme-handler\/nxm=hd2mimnt\.desktop;?[[:space:]]*$/d' "$file"
}

clean_mimeapps "${XDG_CONFIG_HOME:-$HOME/.config}/mimeapps.list"
clean_mimeapps "${DATA_HOME}/applications/mimeapps.list"

echo "已移除 HD2Mimnt 桌面入口、图标与 nxm:// 默认关联。"
