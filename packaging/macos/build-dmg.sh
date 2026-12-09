#!/usr/bin/env bash
set -euo pipefail

# Usage: build-dmg.sh <version> <rid> <dist_dir> <repo_root> <out_dir>
VERSION="${1:?version required}"
RID="${2:?rid required}"
DIST_DIR="${3:?dist_dir required}"
REPO_ROOT="${4:?repo_root required}"
OUT_DIR="${5:?out_dir required}"

STAGE="$(mktemp -d)"
trap 'rm -rf "$STAGE"' EXIT

APP_DIR="$STAGE/dmg/ChipForge Studio.app"
mkdir -p "$APP_DIR/Contents/MacOS" "$APP_DIR/Contents/Resources"

# Copy CLI and GUI publish outputs into Contents/MacOS so shared .NET/native runtime and all .deps.json/.runtimeconfig.json files are present
cp -a "$DIST_DIR/cli/." "$APP_DIR/Contents/MacOS/"
cp -a "$DIST_DIR/gui/." "$APP_DIR/Contents/MacOS/"
chmod +x "$APP_DIR/Contents/MacOS/ChipForge.Gui" "$APP_DIR/Contents/MacOS/ChipForge.Cli"

# Generate chipforge.icns from 256px/512px PNG using sips + iconutil
ICONSET="$STAGE/chipforge.iconset"
mkdir -p "$ICONSET"
SRC_PNG="$REPO_ROOT/src/ChipForge.Gui/Assets/chipforge_icon.png"
for SIZE in 16 32 128 256 512; do
  sips -z "$SIZE" "$SIZE" "$SRC_PNG" --out "$ICONSET/icon_${SIZE}x${SIZE}.png" >/dev/null
  DBL=$((SIZE * 2))
  sips -z "$DBL" "$DBL" "$SRC_PNG" --out "$ICONSET/icon_${SIZE}x${SIZE}@2x.png" >/dev/null
done
iconutil -c icns "$ICONSET" -o "$APP_DIR/Contents/Resources/chipforge.icns"

# Populate Info.plist with numeric/tag version
sed "s/__VERSION__/${VERSION}/g" "$REPO_ROOT/packaging/macos/Info.plist" > "$APP_DIR/Contents/Info.plist"

# Stage /Applications symlink & docs inside DMG
ln -s /Applications "$STAGE/dmg/Applications"
cp "$REPO_ROOT/LICENSE" "$STAGE/dmg/LICENSE"
cp "$REPO_ROOT/README.md" "$STAGE/dmg/README.md"

mkdir -p "$OUT_DIR"
DMG_FILE="$OUT_DIR/ChipForgeStudio-${VERSION}-${RID}.dmg"
hdiutil create -volname "ChipForge Studio" -srcfolder "$STAGE/dmg" -ov -format UDZO "$DMG_FILE"
echo "Built $DMG_FILE"
