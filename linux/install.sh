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
  # Give claude:// links back to the app that had them, if DandyPicker was opening them.
  links="$data/applications/dandypicker-links.desktop"
  was=$(sed -n 's/^X-DandyPicker-Previous=//p' "$links" 2>/dev/null || true)
  if [ -n "$was" ] && command -v xdg-mime >/dev/null &&
     [ "$(xdg-mime query default x-scheme-handler/claude)" = dandypicker-links.desktop ]; then
    xdg-mime default "$was" x-scheme-handler/claude
  fi
  rm -f "$app" "$menu" "$icon" "$links"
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

# Desktops nearly always have these already. Without them the app would close as soon as it opened.
PATH="$PATH:/usr/sbin:/sbin"
if command -v ldconfig >/dev/null; then
  have=$(ldconfig -p)
  missing=
  for lib in libicuuc.so libssl.so libX11.so.6 libICE.so.6 libSM.so.6 libfontconfig.so.1 libsqlite3.so.0 libstdc++.so.6; do
    case "$have" in *"$lib"*) ;; *) missing="$missing $lib" ;; esac
  done
  if [ -n "$missing" ]; then
    echo
    echo "DandyPicker won't open yet: this system is missing$missing."
    if command -v apt-get >/dev/null; then echo "Install the .deb instead, which brings them along."
    elif command -v dnf >/dev/null; then echo "Run: sudo dnf install libicu openssl-libs libX11 libICE libSM fontconfig sqlite-libs libstdc++ libsecret"
    elif command -v pacman >/dev/null; then echo "Run: sudo pacman -Syu --needed icu openssl libx11 libice libsm fontconfig sqlite gcc-libs libsecret"
    else echo "Install them with your package manager."; fi
    echo
  fi
fi
command -v claude-desktop >/dev/null || echo "Claude Desktop isn't on your PATH yet; see https://code.claude.com/docs/en/desktop-linux"
