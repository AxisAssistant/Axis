#!/usr/bin/env bash
set -euo pipefail

if [[ $# -ne 1 ]]; then
  echo "Usage: notarize-macos-app.sh <signed-app-bundle>" >&2
  exit 2
fi
if [[ -z "${AXIS_MACOS_NOTARY_PROFILE:-}" ]]; then
  echo "Set AXIS_MACOS_NOTARY_PROFILE to a notarytool Keychain profile name." >&2
  exit 2
fi

BUNDLE_INPUT="$1"
BUNDLE_PARENT="$(cd "$(dirname "$BUNDLE_INPUT")" && pwd -P)"
BUNDLE="$BUNDLE_PARENT/$(basename "$BUNDLE_INPUT")"
if [[ ! -d "$BUNDLE" || "$BUNDLE" != *.app ]]; then
  echo "The notarization target must be an existing .app bundle." >&2
  exit 2
fi

codesign --verify --deep --strict --verbose=2 "$BUNDLE"
SIGNATURE_DETAILS="$(codesign --display --verbose=4 "$BUNDLE" 2>&1)"
if ! grep -q '^Authority=Developer ID Application:' <<<"$SIGNATURE_DETAILS" ||
   ! grep -q '^Runtime Version=' <<<"$SIGNATURE_DETAILS" ||
   ! grep -q '^Timestamp=' <<<"$SIGNATURE_DETAILS"; then
  echo "The app must use a timestamped Developer ID signature with Hardened Runtime." >&2
  exit 1
fi

TEMP_DIR="$(mktemp -d)"
trap 'rm -rf "$TEMP_DIR"' EXIT
ARCHIVE="$TEMP_DIR/$(basename "$BUNDLE").zip"
ditto --keepParent -c -k "$BUNDLE" "$ARCHIVE"
xcrun notarytool submit "$ARCHIVE" --keychain-profile "$AXIS_MACOS_NOTARY_PROFILE" --wait
xcrun stapler staple "$BUNDLE"
xcrun stapler validate "$BUNDLE"
spctl --assess --type execute --verbose=2 "$BUNDLE"
echo "Notarized and stapled: $BUNDLE"
