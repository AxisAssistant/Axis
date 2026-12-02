#!/usr/bin/env bash
set -euo pipefail

if [[ $# -ne 4 ]]; then
  echo "Usage: package-macos-sandboxed-app.sh <build-output> <app-name> <plugin-id> <output-directory>" >&2
  exit 2
fi

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)"
SOURCE_DIR="$(cd "$1" && pwd -P)"
APP_NAME="$2"
PLUGIN_ID="$3"
OUTPUT_DIR="$(python3 -c 'import pathlib,sys; print(pathlib.Path(sys.argv[1]).resolve())' "$4")"
case "$OUTPUT_DIR/" in
  "$REPO_ROOT/"*) ;;
  *) echo "Output directory must be under the Axis repository." >&2; exit 2 ;;
esac
if [[ ! "$APP_NAME" =~ ^[A-Za-z0-9._-]+$ || ! "$PLUGIN_ID" =~ ^[A-Za-z0-9._-]+$ ]]; then
  echo "App name and plugin ID contain unsupported characters." >&2
  exit 2
fi

EXECUTABLE="$SOURCE_DIR/$APP_NAME"
if [[ ! -x "$EXECUTABLE" || ! -f "$EXECUTABLE" ]]; then
  echo "Build output for '$APP_NAME' is incomplete." >&2
  exit 1
fi

IDENTIFIER="com.axis.plugin.$(printf '%s' "$PLUGIN_ID" | shasum -a 256 | awk '{print substr($1,1,32)}' | tr 'A-F' 'a-f')"
BUNDLE="$OUTPUT_DIR/$APP_NAME.app"
if [[ "$BUNDLE" != "$REPO_ROOT/"* ]]; then
  echo "Refusing to replace a bundle outside the Axis repository." >&2
  exit 2
fi
mkdir -p "$OUTPUT_DIR"
rm -rf "$BUNDLE"
mkdir -p "$BUNDLE/Contents/MacOS"
cp -R "$SOURCE_DIR/." "$BUNDLE/Contents/MacOS/"
find "$BUNDLE/Contents/MacOS" -type f -name '*.pdb' -delete
chmod u+x "$BUNDLE/Contents/MacOS/$APP_NAME"

cat > "$BUNDLE/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleExecutable</key><string>$APP_NAME</string>
  <key>CFBundleIdentifier</key><string>$IDENTIFIER</string>
  <key>CFBundleName</key><string>$APP_NAME</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleVersion</key><string>1</string>
</dict>
</plist>
PLIST

ENTITLEMENTS="$(mktemp)"
trap 'rm -f "$ENTITLEMENTS"' EXIT
cat > "$ENTITLEMENTS" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>com.apple.security.app-sandbox</key><true/>
  <key>com.apple.security.cs.allow-jit</key><true/>
</dict>
</plist>
PLIST
plutil -lint "$BUNDLE/Contents/Info.plist" "$ENTITLEMENTS" >/dev/null
SIGNING_IDENTITY="${AXIS_MACOS_SIGNING_IDENTITY:--}"
codesign_with_identity() {
  if [[ "$SIGNING_IDENTITY" == "-" ]]; then
    codesign --force --sign "$SIGNING_IDENTITY" "$@"
  else
    codesign --force --sign "$SIGNING_IDENTITY" --options runtime --timestamp "$@"
  fi
}
# Sign native code from the inside out. `--deep` during signing also treats some
# .NET browser-WASM asset directories as nested code, which codesign rejects.
while IFS= read -r -d '' CANDIDATE; do
  [[ "$CANDIDATE" == "$EXECUTABLE" ]] && continue
  if file -b "$CANDIDATE" | grep -q 'Mach-O'; then
    codesign_with_identity "$CANDIDATE"
  fi
done < <(find "$BUNDLE/Contents/MacOS" -type f -print0)
codesign_with_identity --entitlements "$ENTITLEMENTS" "$BUNDLE"
codesign --verify --deep --strict --verbose=2 "$BUNDLE"
echo "Packaged signed App Sandbox helper: $BUNDLE"
