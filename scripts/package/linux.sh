#!/usr/bin/env bash
set -euo pipefail

RID="${1:-linux-x64}"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
VERSION="${VERSION:-v$(sed -n 's/.*<Version[^>]*>\([^<]*\)<\/Version>.*/\1/p' "$ROOT/iLearn/iLearn.csproj")}"
[[ "$VERSION" =~ ^v[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "Expected vX.Y.Z"; exit 2; }
DEB_VERSION="${VERSION#v}"
[[ "$RID" == "linux-x64" ]] || exit 2
PUBLISH_DIR="$ROOT/artifacts/publish/$RID"
PACKAGE_ROOT="$ROOT/artifacts/package"
APP_DIR="$PACKAGE_ROOT/Caption-$VERSION-$RID"
TAR_PATH="$PACKAGE_ROOT/Caption-$VERSION-$RID.tar.gz"
DEB_ROOT="$PACKAGE_ROOT/deb-root"
DEB_PATH="$PACKAGE_ROOT/Caption-$VERSION-$RID.deb"

rm -rf "$PUBLISH_DIR" "$APP_DIR" "$TAR_PATH" "$DEB_ROOT" "$DEB_PATH"
mkdir -p "$APP_DIR" "$PACKAGE_ROOT"

dotnet publish "$ROOT/iLearn/iLearn.csproj" \
  -c Release \
  -r "$RID" \
  --self-contained true \
  -p:Version="${VERSION#v}" \
  -p:PublishSingleFile=false \
  -p:PublishTrimmed=false \
  -o "$PUBLISH_DIR"

cp -R "$PUBLISH_DIR"/. "$APP_DIR/"
chmod +x "$APP_DIR/Caption"

(cd "$PACKAGE_ROOT" && tar -czf "$TAR_PATH" "Caption-$VERSION-$RID")

if command -v dpkg-deb >/dev/null 2>&1; then
  mkdir -p "$DEB_ROOT/DEBIAN" "$DEB_ROOT/opt/Caption" "$DEB_ROOT/usr/bin"
  cp -R "$PUBLISH_DIR"/. "$DEB_ROOT/opt/Caption/"
  chmod +x "$DEB_ROOT/opt/Caption/Caption"
  ln -s /opt/Caption/Caption "$DEB_ROOT/usr/bin/caption"
  install -Dm644 "$ROOT/iLearn/Assets/Caption.png" "$DEB_ROOT/usr/share/icons/hicolor/512x512/apps/caption.png"
  mkdir -p "$DEB_ROOT/usr/share/applications"
  cat > "$DEB_ROOT/usr/share/applications/caption.desktop" <<DESKTOP
[Desktop Entry]
Type=Application
Name=Caption
Name[zh_CN]=课笺 Caption
Exec=/opt/Caption/Caption
Icon=caption
Categories=Education;AudioVideo;
DESKTOP
  cat > "$DEB_ROOT/DEBIAN/control" <<CONTROL
Package: caption
Version: $DEB_VERSION
Section: education
Priority: optional
Architecture: amd64
Maintainer: Caption contributors
Description: Caption lecture player and subtitle editor
CONTROL
  dpkg-deb --build "$DEB_ROOT" "$DEB_PATH"
fi

echo "Created:"
echo "  $TAR_PATH"
if [[ -f "$DEB_PATH" ]]; then
  echo "  $DEB_PATH"
fi
