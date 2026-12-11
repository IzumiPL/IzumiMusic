#!/usr/bin/env sh
# 把 izumimusic.desktop 和图标装进 XDG 数据目录。
#
# 说明：程序启动时已经会自己做这件事（Services/DesktopEntryInstaller.cs），
# 这个脚本是给「不打算启动程序」的场景用的：打包脚本、CI、或者想顺手装到系统目录。
# 它的模板和程序读的是同一份 Assets/izumimusic.desktop，不会两边内容走岔。
#
# 为什么需要这一步：MPRIS 的 DesktopEntry 只是一个「文件名」（不带 .desktop），
# 桌面环境要拿着它去 $XDG_DATA_DIRS/applications 里翻到对应文件，才能显示
# 应用名和图标。文件不存在时 GNOME 会老老实实写 Unknown，媒体卡就成了灰块 + 无名。
#
# 用法：
#   ./Packaging/install-desktop.sh                                   # 装到 ~/.local/share
#   ./Packaging/install-desktop.sh /usr/local/share                  # 装到系统目录（要写权限）
#   ./Packaging/install-desktop.sh ~/.local/share /path/to/IzumiMusic  # 指定二进制
set -eu

here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/.." && pwd)

prefix=${1:-${XDG_DATA_HOME:-$HOME/.local/share}}
exe=${2:-}

# 没指定就按「已装进 PATH」→「发布产物」→「调试产物」的顺序猜一个。
if [ -z "$exe" ]; then
  if command -v izumimusic >/dev/null 2>&1; then
    exe=$(command -v izumimusic)
  elif [ -x "$root/bin/Release/net10.0/linux-x64/publish/IzumiMusic" ]; then
    exe="$root/bin/Release/net10.0/linux-x64/publish/IzumiMusic"
  else
    exe="$root/bin/Debug/net10.0/IzumiMusic"
  fi
fi

if [ ! -x "$exe" ]; then
  echo "找不到可执行文件：$exe" >&2
  echo "先把项目构建一遍，或用第二个参数指定路径。" >&2
  exit 1
fi

apps="$prefix/applications"
icons="$prefix/icons/hicolor/256x256/apps"
mkdir -p "$apps" "$icons"

# Exec 里的引号、反引号、$ 和空格都得挡一下，路径带空格时按 desktop entry 规范要加引号转义。
escaped=$(printf '%s' "$exe" | sed 's/\\/\\\\/g; s/"/\\"/g; s/`/\\`/g; s/\$/\\$/g')

# 不带 %U：程序不处理「用我打开某个文件」，多传一个路径参数只会让启动参数变乱。
sed "s|^Exec=.*|Exec=\"$escaped\"|" "$root/Assets/izumimusic.desktop" > "$apps/izumimusic.desktop"
chmod 644 "$apps/izumimusic.desktop"

cp "$root/Assets/app.png" "$icons/izumimusic.png"
chmod 644 "$icons/izumimusic.png"

# 这两个工具在某些精简系统上没有，缺了也只是索引晚一点刷新，不算失败。
update-desktop-database "$apps" >/dev/null 2>&1 || true
gtk-update-icon-cache -f -t "$prefix/icons/hicolor" >/dev/null 2>&1 || true

if command -v desktop-file-validate >/dev/null 2>&1; then
  desktop-file-validate "$apps/izumimusic.desktop" || exit 2
fi

echo "已安装：$apps/izumimusic.desktop"
echo "Exec 指向：$exe"
echo "图标：$icons/izumimusic.png"
echo "重新登录后 GNOME 的通知中心就会把媒体卡显示成 IzumiMusic。"
