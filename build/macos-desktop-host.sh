#!/bin/sh
# Builds Elio's screen helper for a Mac. Run it on a Mac:
#
#   sh build/macos-desktop-host.sh <out-dir>
#
# With MACOS_SIGN_IDENTITY set it is signed with that certificate, and what the user allows it stays allowed
# from one build to the next. Without it the signature is ad-hoc, and macOS asks again after every change.
set -eu

OUT=$1
ROOT=$(cd "$(dirname "$0")/.." && pwd)
APP="$OUT/Elio Desktop Host.app"

rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"

# Elio's own icon, so that the helper is known for what it is in System Settings. No larger than is shown there.
ICONSET=$(mktemp -d)/Elio.iconset
mkdir "$ICONSET"
for size in 16 32 128 256; do
    double=$((size * 2))
    sips -z $size $size "$ROOT/web/Elio.Web/wwwroot/img/icon-512.png" --out "$ICONSET/icon_${size}x${size}.png" > /dev/null
    sips -z $double $double "$ROOT/web/Elio.Web/wwwroot/img/icon-512.png" --out "$ICONSET/icon_${size}x${size}@2x.png" > /dev/null
done
iconutil -c icns "$ICONSET" -o "$APP/Contents/Resources/Elio.icns"
rm -rf "$(dirname "$ICONSET")"
# One program for both kinds of Mac: the helper is sent to whichever the server turns out to be.
SLICES=$(mktemp -d)
for arch in arm64 x86_64; do
    swiftc -O -swift-version 5 -target "$arch-apple-macos13.0" "$ROOT/src/Elio.MacHost/main.swift" -o "$SLICES/$arch"
done
lipo -create "$SLICES/arm64" "$SLICES/x86_64" -output "$APP/Contents/MacOS/elio-desktop-host"
rm -rf "$SLICES"

cat > "$APP/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key>
  <string>Elio Desktop Host</string>
  <key>CFBundleDisplayName</key>
  <string>Elio Desktop Host</string>
  <key>CFBundleIdentifier</key>
  <string>sh.elio.desktop-host</string>
  <key>CFBundleExecutable</key>
  <string>elio-desktop-host</string>
  <key>CFBundleIconFile</key>
  <string>Elio</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleShortVersionString</key>
  <string>0.1</string>
  <key>LSMinimumSystemVersion</key>
  <string>13.0</string>
  <key>LSUIElement</key>
  <true/>
</dict>
</plist>
EOF

codesign --force --sign "${MACOS_SIGN_IDENTITY:--}" "$APP"

# The form Elio carries it in: put it in build/mac-host/ before building Elio for Windows or Android.
ditto -c -k --keepParent "$APP" "$OUT/elio-desktop-host.zip"
echo "$APP"
echo "$OUT/elio-desktop-host.zip"
