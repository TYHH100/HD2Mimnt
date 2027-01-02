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

# 桌面入口的 Exec 指向本目录的 HD2Mimnt.UI，浏览器或 xdg-open 打开 nxm:// 时会直接启动它。
# 若目录链上有其他用户可写的位置（例如 /tmp、共享目录或权限过宽的目录），他人就能替换
# HD2Mimnt.UI，在用户点击链接时以用户身份执行。因此从程序一路向上检查到 /：
# 属主必须是当前用户或 root；其他用户不可写；同组可写仅当属组是当前用户主组（umask 002 下解压得到的 775）。
UNSAFE_PATH=""
is_safe_path() {
  local target="$1" uid gid owner group mode
  uid="$(id -u)"
  gid="$(id -g)"
  while :; do
    owner="$(stat -L -c '%u' -- "$target" 2>/dev/null || true)"
    group="$(stat -L -c '%g' -- "$target" 2>/dev/null || true)"
    mode="$(stat -L -c '%a' -- "$target" 2>/dev/null || true)"
    if [ -z "$owner" ] || [ -z "$group" ] || [ -z "$mode" ] ||
       { [ "$owner" != "$uid" ] && [ "$owner" != "0" ]; } ||
       [ $(( 8#$mode & 8#002 )) -ne 0 ] ||
       { [ $(( 8#$mode & 8#020 )) -ne 0 ] && [ "$group" != "$gid" ]; }; then
      UNSAFE_PATH="$target"
      return 1
    fi
    [ "$target" = "/" ] && return 0
    target="$(dirname -- "$target")"
  done
}

for target in "$APP_EXEC" "$SCRIPT_DIR"; do
  if ! is_safe_path "$target"; then
    echo "拒绝安装：${UNSAFE_PATH} 不属于当前用户，或可被其他用户写入。" >&2
    echo "请把发布包解压到仅当前用户可写的目录（例如 \$HOME/HD2Mimnt，不要放在 /tmp 或共享目录）后重新运行 ./install.sh。" >&2
    exit 1
  fi
done

# 控制字符（含换行）会破坏 .desktop 的行结构，直接拒绝而不是写出残缺入口。
case "$APP_EXEC" in
  *[[:cntrl:]]*)
    echo "拒绝安装：安装路径包含控制字符，无法写入桌面入口：$APP_EXEC" >&2
    exit 1
    ;;
esac

# XDG 规范要求这些变量为绝对路径；为空或相对路径时回退默认目录，避免在当前目录下创建/覆盖文件。
DATA_HOME="${XDG_DATA_HOME:-$HOME/.local/share}"
case "$DATA_HOME" in
  /*) ;;
  *) DATA_HOME="$HOME/.local/share" ;;
esac
APPS_DIR="${DATA_HOME}/applications"
ICON_BASE="${DATA_HOME}/icons/hicolor"
DESKTOP_FILE="${APPS_DIR}/hd2mimnt.desktop"
TEMPLATE="${SCRIPT_DIR}/hd2mimnt.desktop.in"

if [ ! -f "$TEMPLATE" ]; then
  echo "缺少桌面入口模板：$TEMPLATE" >&2
  exit 1
fi

mkdir -p "$APPS_DIR" "${ICON_BASE}/scalable/apps"

# 按 Desktop Entry 规范给 Exec 加引号：转义 "、`、$、\；字面 % 必须写成 %%（否则会被当作字段码）。
quote_exec() {
  local value="$1"
  value="${value//\\/\\\\}"
  value="${value//\"/\\\"}"
  value="${value//\$/\\\$}"
  value="${value//\`/\\\`}"
  value="${value//%/%%}"
  printf '"%s"' "$value"
}

ESCAPE_EXEC="$(quote_exec "$APP_EXEC") %u"
SED_ESCAPE="$(printf '%s' "$ESCAPE_EXEC" | sed -e 's/[\\&|]/\\&/g')"
# 先写临时文件再原子替换：渲染失败时不会留下空或残缺的桌面入口，也不会跟随已有软链写入。
TMP_DESKTOP="$(mktemp "${APPS_DIR}/.hd2mimnt.desktop.XXXXXX")"
trap 'rm -f "$TMP_DESKTOP"' EXIT
sed "s|@APP_EXEC@|${SED_ESCAPE}|g" "$TEMPLATE" > "$TMP_DESKTOP"
chmod 644 "$TMP_DESKTOP"
mv -f "$TMP_DESKTOP" "$DESKTOP_FILE"
trap - EXIT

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
    ""|hd2mimnt.desktop)
      xdg-mime default hd2mimnt.desktop x-scheme-handler/nxm || true
      ;;
    *)
      echo "已保留现有 nxm:// 处理器：${current_default}（可在桌面默认应用设置中改为 HD2Mimnt）"
      ;;
  esac
fi

echo "已安装 HD2Mimnt 桌面入口：${DESKTOP_FILE}"
echo "程序位置：${APP_EXEC}"
