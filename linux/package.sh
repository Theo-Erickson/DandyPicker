#!/bin/sh
# Packs a published build (dist/<rid>/DandyPicker) for people to download:
#   dist/DandyPicker-<rid>.tar.gz          any distro: unpack, run ./install.sh
#   dist/DandyPicker-<rid>.deb             Ubuntu, Debian and relatives
# Usage: linux/package.sh linux-x64|linux-arm64 [version]
set -e
cd "$(dirname "$0")/.."
rid=$1
case "$rid" in
  linux-x64) arch=amd64 ;;
  linux-arm64) arch=arm64 ;;
  *) echo "Usage: linux/package.sh linux-x64|linux-arm64 [version]" >&2; exit 1 ;;
esac
version=${2:-$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' src/DandyPicker.csproj)}
bin="dist/$rid/DandyPicker"
[ -f "$bin" ] || { echo "Build it first: $bin isn't there." >&2; exit 1; }
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

# ----- .tar.gz
t="$work/DandyPicker"
mkdir "$t"
install -m 755 "$bin" "$t/DandyPicker"
install -m 755 linux/install.sh "$t/install.sh"
install -m 644 linux/dandypicker.desktop "$t/dandypicker.desktop"
install -m 644 dandelion.png "$t/dandypicker.png"
tar -C "$work" --owner=0 --group=0 -czf "dist/DandyPicker-$rid.tar.gz" DandyPicker
echo "Made dist/DandyPicker-$rid.tar.gz"

# ----- .deb
command -v dpkg-deb >/dev/null || { echo "No dpkg-deb here, so no .deb."; exit 0; }
d="$work/deb"
mkdir -p "$d/DEBIAN" "$d/usr/bin"
chmod 755 "$d"
install -D -m 755 "$bin" "$d/usr/lib/dandypicker/DandyPicker"
ln -s ../lib/dandypicker/DandyPicker "$d/usr/bin/dandypicker"
install -D -m 644 linux/dandypicker.desktop "$d/usr/share/applications/dandypicker.desktop"
install -D -m 644 dandelion.png "$d/usr/share/icons/hicolor/256x256/apps/dandypicker.png"
cat > "$d/DEBIAN/control" <<END
Package: dandypicker
Version: $version
Architecture: $arch
Maintainer: Theo-Erickson <Theo-Erickson@users.noreply.github.com>
Installed-Size: $(du -sk "$d/usr" | cut -f1)
Depends: libc6, libstdc++6, libssl3 | libssl3t64, libicu78 | libicu76 | libicu74 | libicu72 | libicu70, libx11-6, libice6, libsm6, libfontconfig1, libsqlite3-0
Recommends: claude-desktop, libsecret-1-0, xdg-utils
Section: utils
Priority: optional
Homepage: https://github.com/Theo-Erickson/DandyPicker
Description: Run several Claude Desktop accounts side by side
 Each profile is its own Claude Desktop, with its own sign-in and chats.
END
dpkg-deb --root-owner-group --build "$d" "dist/DandyPicker-$rid.deb" >/dev/null
echo "Made dist/DandyPicker-$rid.deb"
