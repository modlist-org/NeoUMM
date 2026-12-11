#!/usr/bin/env bash
set -euo pipefail

# Builds NeoUMM.app (ad-hoc signed, with icon + CLI beside GUI) and wraps it in a drag-to-Applications .dmg.
BIN_DIR="${1:?usage: package-macos.sh <bin-dir> <version> <out-dmg>}"
VERSION="${2:?usage: package-macos.sh <bin-dir> <version> <out-dmg>}"
OUT_DMG="${3:?usage: package-macos.sh <bin-dir> <version> <out-dmg>}"
PKG_DIR="$(cd "$(dirname "$0")" && pwd)"

STAGE="$(mktemp -d)"
trap 'rm -rf "$STAGE"' EXIT

APP="$STAGE/dmg/NeoUMM.app"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"

install -m 0755 "$BIN_DIR/neoumm-installer" "$APP/Contents/MacOS/neoumm-installer"
install -m 0755 "$BIN_DIR/neoumm" "$APP/Contents/MacOS/neoumm"

if command -v iconutil >/dev/null 2>&1 && command -v sips >/dev/null 2>&1; then
  ICONSET="$STAGE/AppIcon.iconset"
  mkdir -p "$ICONSET"
  for size in 16 32 128 256 512; do
    sips -z "$size" "$size" "$PKG_DIR/icon.png" --out "$ICONSET/icon_${size}x${size}.png" >/dev/null
    double=$((size * 2))
    if [ "$double" -le 512 ]; then
      sips -z "$double" "$double" "$PKG_DIR/icon.png" --out "$ICONSET/icon_${size}x${size}@2x.png" >/dev/null
    fi
  done
  cp "$PKG_DIR/icon.png" "$ICONSET/icon_512x512.png"
  iconutil -c icns "$ICONSET" -o "$APP/Contents/Resources/AppIcon.icns"
else
  # macOS 10.7+ natively decodes PNG chunks (ic09 = 512x512 PNG) inside .icns.
  python3 - "$PKG_DIR/icon.png" "$APP/Contents/Resources/AppIcon.icns" <<'PY'
import struct, sys
data = open(sys.argv[1], "rb").read()
chunk = b"ic09" + struct.pack(">I", 8 + len(data)) + data
with open(sys.argv[2], "wb") as f:
    f.write(b"icns" + struct.pack(">I", 8 + len(chunk)) + chunk)
PY
fi

cat > "$APP/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleDevelopmentRegion</key>
  <string>en</string>
  <key>CFBundleExecutable</key>
  <string>neoumm-installer</string>
  <key>CFBundleIconFile</key>
  <string>AppIcon</string>
  <key>CFBundleIdentifier</key>
  <string>org.modlist.neoumm</string>
  <key>CFBundleInfoDictionaryVersion</key>
  <string>6.0</string>
  <key>CFBundleName</key>
  <string>NeoUMM</string>
  <key>CFBundleDisplayName</key>
  <string>NeoUMM</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleShortVersionString</key>
  <string>${VERSION}</string>
  <key>CFBundleVersion</key>
  <string>${VERSION}</string>
  <key>LSMinimumSystemVersion</key>
  <string>11.0</string>
  <key>NSHighResolutionCapable</key>
  <true/>
</dict>
</plist>
EOF

if command -v codesign >/dev/null 2>&1; then
  codesign --force --deep --sign - "$APP"
else
  rcodesign sign "$APP"
fi
ln -s /Applications "$STAGE/dmg/Applications"

mkdir -p "$(dirname "$OUT_DMG")"
if command -v hdiutil >/dev/null 2>&1; then
  hdiutil create -volname "NeoUMM" -srcfolder "$STAGE/dmg" -ov -format UDZO "$OUT_DMG"
else
  genisoimage -V "NeoUMM" -D -R -apple -no-pad -o "$STAGE/raw.iso" "$STAGE/dmg"
  dmg "$STAGE/raw.iso" "$OUT_DMG"
fi
