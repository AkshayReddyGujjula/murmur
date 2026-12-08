#!/bin/zsh
# Builds macos/build/Murmur.app (release, ad-hoc signed). Version and icon are shared with Windows.
set -euo pipefail
cd "${0:A:h}/.."
VERSION=$(cat ../VERSION)
BUILD=${VERSION%%-*}   # CFBundleVersion must be numeric (0.1.0-beta.4 -> 0.1.0)
APP=build/Murmur.app

swift build -c release
BIN=$(swift build -c release --show-bin-path)/Murmur

rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp "$BIN" "$APP/Contents/MacOS/Murmur"
sed -e "s/__VERSION__/$VERSION/g" -e "s/__BUILD__/$BUILD/g" Resources/Info.plist > "$APP/Contents/Info.plist"

ICONSET=build/Murmur.iconset
rm -rf "$ICONSET" && mkdir -p "$ICONSET"
for size in 16 32 128 256; do
  sips -z $size $size ../assets/murmur.png --out "$ICONSET/icon_${size}x${size}.png" >/dev/null
  double=$((size * 2))
  sips -z $double $double ../assets/murmur.png --out "$ICONSET/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$ICONSET" -o "$APP/Contents/Resources/Murmur.icns"
rm -rf "$ICONSET"

codesign --force --sign - --identifier io.github.akshayreddygujjula.murmur "$APP"
echo "Built $APP ($VERSION)"
