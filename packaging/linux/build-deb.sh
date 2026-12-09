#!/usr/bin/env bash
set -euo pipefail

# Usage: build-deb.sh <version> <rid: linux-x64|linux-arm64> <dist_dir> <repo_root> <out_dir>
VERSION="${1:?version required}"
RID="${2:?rid required}"
DIST_DIR="${3:?dist_dir required}"
REPO_ROOT="${4:?repo_root required}"
OUT_DIR="${5:?out_dir required}"

case "$RID" in
  linux-x64)   DEB_ARCH="amd64" ;;
  linux-arm64) DEB_ARCH="arm64" ;;
  *) echo "Unsupported RID: $RID" >&2; exit 1 ;;
esac

# Debian package version must start with a digit and use ~ for pre-release sorting
DEB_VERSION="${VERSION//-/\~}"
PKG_NAME="chipforge-studio"
STAGE="$(mktemp -d)"
trap 'rm -rf "$STAGE"' EXIT

mkdir -p \
  "$STAGE/DEBIAN" \
  "$STAGE/opt/chipforge-studio/gui" \
  "$STAGE/opt/chipforge-studio/cli" \
  "$STAGE/usr/bin" \
  "$STAGE/usr/share/applications" \
  "$STAGE/usr/share/mime/packages" \
  "$STAGE/usr/share/icons/hicolor/256x256/apps" \
  "$STAGE/usr/share/doc/chipforge-studio"

cp -a "$DIST_DIR/gui/." "$STAGE/opt/chipforge-studio/gui/"
cp -a "$DIST_DIR/cli/." "$STAGE/opt/chipforge-studio/cli/"
chmod +x "$STAGE/opt/chipforge-studio/gui/ChipForge.Gui" "$STAGE/opt/chipforge-studio/cli/ChipForge.Cli"

ln -s /opt/chipforge-studio/gui/ChipForge.Gui "$STAGE/usr/bin/chipforge-studio"
ln -s /opt/chipforge-studio/cli/ChipForge.Cli "$STAGE/usr/bin/chipforge"

cp "$REPO_ROOT/packaging/linux/chipforge-studio.desktop" "$STAGE/usr/share/applications/chipforge-studio.desktop"
cp "$REPO_ROOT/packaging/linux/chipforge-studio.xml" "$STAGE/usr/share/mime/packages/chipforge-studio.xml"
cp "$REPO_ROOT/src/ChipForge.Gui/Assets/chipforge_icon.png" "$STAGE/usr/share/icons/hicolor/256x256/apps/chipforge-studio.png"
cp "$REPO_ROOT/LICENSE" "$STAGE/usr/share/doc/chipforge-studio/LICENSE"
cp "$REPO_ROOT/README.md" "$STAGE/usr/share/doc/chipforge-studio/README.md"

cat > "$STAGE/DEBIAN/control" <<EOF
Package: $PKG_NAME
Version: $DEB_VERSION
Section: sound
Priority: optional
Architecture: $DEB_ARCH
Depends: libasound2 | libasound2t64, libx11-6, libice6, libsm6, libfontconfig1
Maintainer: Andre Reichelt <andre@vonblankenburg.de>
Homepage: https://github.com/AndreR/chipforge-studio
Description: C64 SID Music & SoundFont Studio
 ChipForge Studio converts MIDI and audio to authentic C64 SID music,
 featuring a reSID-fp DSP engine, SidFont SoundFont banks, and GoatTracker 2 export.
EOF

cat > "$STAGE/DEBIAN/postinst" <<'EOF'
#!/bin/sh
set -e
if command -v update-mime-database >/dev/null 2>&1; then
  update-mime-database /usr/share/mime || true
fi
if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database /usr/share/applications || true
fi
EOF
chmod 0755 "$STAGE/DEBIAN/postinst"

cat > "$STAGE/DEBIAN/postrm" <<'EOF'
#!/bin/sh
set -e
if command -v update-mime-database >/dev/null 2>&1; then
  update-mime-database /usr/share/mime || true
fi
if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database /usr/share/applications || true
fi
EOF
chmod 0755 "$STAGE/DEBIAN/postrm"

mkdir -p "$OUT_DIR"
DEB_FILE="$OUT_DIR/chipforge-studio_${VERSION}_${DEB_ARCH}.deb"
dpkg-deb --build --root-owner-group "$STAGE" "$DEB_FILE"
echo "Built $DEB_FILE"
