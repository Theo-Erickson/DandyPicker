#!/bin/sh
# Builds DandyPicker for Linux here: one file, nothing to install. Needs the .NET 10 SDK (dot.net).
#   ./build.sh            builds ./DandyPicker for this computer
#   ./build.sh --package  also makes the .deb and .tar.gz in dist/
set -e
cd "$(dirname "$0")"
case "$(uname -m)" in
  x86_64) rid=linux-x64 ;;
  aarch64|arm64) rid=linux-arm64 ;;
  *) echo "DandyPicker builds for x86_64 and arm64, not $(uname -m)." >&2; exit 1 ;;
esac
dotnet publish src/DandyPicker.csproj -c Release -r "$rid" -o "dist/$rid" -nologo
# Moved aside rather than overwritten, so this works while DandyPicker is open.
rm -f DandyPicker
cp "dist/$rid/DandyPicker" DandyPicker
echo "Built DandyPicker"
if [ "$1" = "--package" ]; then sh linux/package.sh "$rid"; fi
