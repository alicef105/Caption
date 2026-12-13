#!/usr/bin/env bash
set -euo pipefail

RID="${1:-osx-arm64}"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
VERSION="${VERSION:-v$(sed -n 's/.*<Version[^>]*>\([^<]*\)<\/Version>.*/\1/p' "$ROOT/iLearn/iLearn.csproj")}"
[[ "$VERSION" =~ ^v[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "Expected vX.Y.Z"; exit 2; }
[[ "$RID" == "osx-arm64" || "$RID" == "osx-x64" ]] || exit 2
PUBLISH_DIR="$ROOT/artifacts/publish/$RID"
PACKAGE_DIR="$ROOT/artifacts/package/$RID"
APP_DIR="$PACKAGE_DIR/Caption.app"
CONTENTS_DIR="$APP_DIR/Contents"
MACOS_DIR="$CONTENTS_DIR/MacOS"
RESOURCES_DIR="$CONTENTS_DIR/Resources"
DMG_PATH="$ROOT/artifacts/package/Caption-$VERSION-$RID-unsigned.dmg"
ZIP_PATH="$ROOT/artifacts/package/Caption-$VERSION-$RID.zip"

rm -rf "$PUBLISH_DIR" "$PACKAGE_DIR" "$DMG_PATH" "$ZIP_PATH"
mkdir -p "$MACOS_DIR" "$RESOURCES_DIR"

dotnet publish "$ROOT/iLearn/iLearn.csproj" \
  -c Release \
  -r "$RID" \
  --self-contained true \
  -p:Version="${VERSION#v}" \
  -p:PublishSingleFile=false \
  -p:PublishTrimmed=false \
  -o "$PUBLISH_DIR"

cp -R "$PUBLISH_DIR"/. "$MACOS_DIR/"
chmod +x "$MACOS_DIR/Caption"

ICONSET="$PACKAGE_DIR/Caption.iconset"
mkdir -p "$ICONSET"
for size in 16 32 128 256 512; do
  sips -z "$size" "$size" "$ROOT/iLearn/Assets/Caption.png" --out "$ICONSET/icon_${size}x${size}.png" >/dev/null
  sips -z "$((size*2))" "$((size*2))" "$ROOT/iLearn/Assets/Caption.png" --out "$ICONSET/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$ICONSET" -o "$RESOURCES_DIR/Caption.icns"

cat > "$CONTENTS_DIR/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleExecutable</key>
  <string>Caption</string>
  <key>CFBundleIconFile</key>
  <string>Caption.icns</string>
  <key>CFBundleIdentifier</key>
  <string>org.caption.lectureplayer</string>
  <key>CFBundleName</key>
  <string>Caption</string>
  <key>CFBundleDisplayName</key>
  <string>Caption</string>
  <key>CFBundleVersion</key>
  <string>${VERSION#v}</string>
  <key>CFBundleShortVersionString</key>
  <string>${VERSION#v}</string>
  <key>LSMinimumSystemVersion</key>
  <string>12.0</string>
  <key>NSHighResolutionCapable</key>
  <true/>
</dict>
</plist>
PLIST

if command -v hdiutil >/dev/null 2>&1; then
  hdiutil create -volname "Caption" -srcfolder "$APP_DIR" -ov -format UDZO "$DMG_PATH"
fi

(cd "$PACKAGE_DIR" && zip -qry "$ZIP_PATH" "Caption.app")

echo "Created:"
if [[ -f "$DMG_PATH" ]]; then
  echo "  $DMG_PATH"
fi
echo "  $ZIP_PATH"
