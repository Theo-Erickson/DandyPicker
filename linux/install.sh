#!/bin/sh
# Installs DandyPicker for you alone, without root: the app and its app menu entry, under ~/.local.
#   ./install.sh              install, or update
#   ./install.sh --uninstall  remove it (your profiles and their data stay)
set -e
cd "$(dirname "$0")"
data=${XDG_DATA_HOME:-$HOME/.local/share}
app="$HOME/.local/bin/dandypicker"
menu="$data/applications/dandypicker.desktop"
icon="$data/icons/hicolor/256x256/apps/dandypicker.png"

if [ "$1" = "--uninstall" ]; then
  rm -f "$app" "$menu" "$icon"
  echo "Removed DandyPicker. Its settings are still in ${XDG_CONFIG_HOME:-$HOME/.config}/DandyPicker."
  exit 0
fi

mkdir -p "$(dirname "$app")" "$(dirname "$menu")" "$(dirname "$icon")"
rm -f "$app"   # so updating works while it's open
install -m 755 DandyPicker "$app"
install -m 644 dandypicker.png "$icon"
# The full path, since ~/.local/bin isn't on every desktop's PATH.
sed "s|^Exec=.*|Exec=\"$app\"|" dandypicker.desktop > "$menu"
echo "Installed DandyPicker. It's in your app menu, or run $app"
command -v claude-desktop >/dev/null || echo "Claude Desktop isn't on your PATH yet; see https://code.claude.com/docs/en/desktop-linux"
