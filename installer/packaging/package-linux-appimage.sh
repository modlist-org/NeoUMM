#!/usr/bin/env bash
set -euo pipefail

# Builds NeoUMM-linux-x64.AppImage from compiled neoumm-installer + neoumm binaries.
BIN_DIR="${1:?usage: package-linux-appimage.sh <bin-dir> <out-file>}"
OUT_FILE="${2:?usage: package-linux-appimage.sh <bin-dir> <out-file>}"
PKG_DIR="$(cd "$(dirname "$0")" && pwd)"

STAGE="$(mktemp -d)"
trap 'rm -rf "$STAGE"' EXIT

APPDIR="$STAGE/NeoUMM.AppDir"
mkdir -p "$APPDIR/usr/bin" "$APPDIR/usr/share/applications" "$APPDIR/usr/share/icons/hicolor/512x512/apps"

install -m 0755 "$BIN_DIR/neoumm-installer" "$APPDIR/usr/bin/neoumm-installer"
install -m 0755 "$BIN_DIR/neoumm" "$APPDIR/usr/bin/neoumm"
install -m 0644 "$PKG_DIR/neoumm.desktop" "$APPDIR/neoumm.desktop"
install -m 0644 "$PKG_DIR/neoumm.desktop" "$APPDIR/usr/share/applications/neoumm.desktop"
install -m 0644 "$PKG_DIR/icon.png" "$APPDIR/neoumm.png"
install -m 0644 "$PKG_DIR/icon.png" "$APPDIR/.DirIcon"
install -m 0644 "$PKG_DIR/icon.png" "$APPDIR/usr/share/icons/hicolor/512x512/apps/neoumm.png"

cat > "$APPDIR/AppRun" <<'EOF'
#!/bin/sh
HERE="$(dirname "$(readlink -f "$0")")"
exec "$HERE/usr/bin/neoumm-installer" "$@"
EOF
chmod 0755 "$APPDIR/AppRun"

APPIMAGETOOL="$STAGE/appimagetool-x86_64.AppImage"
curl -fsSL -o "$APPIMAGETOOL" \
  "https://github.com/AppImage/appimagetool/releases/download/continuous/appimagetool-x86_64.AppImage"
chmod 0755 "$APPIMAGETOOL"

mkdir -p "$(dirname "$OUT_FILE")"
ARCH=x86_64 "$APPIMAGETOOL" --appimage-extract-and-run --no-appstream "$APPDIR" "$OUT_FILE"
chmod 0755 "$OUT_FILE"
