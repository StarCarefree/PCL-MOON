#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"

RID="osx-arm64"
VERSION="1.0.0"
BUNDLE_VERSION=""
OUTPUT_ROOT="$REPO_ROOT/artifacts/mac"
SIGN_IDENTITY=""
DO_NOTARIZE=0
CREATE_DMG=0
ICNS_PATH=""

while [[ $# -gt 0 ]]; do
  case "$1" in
    --rid)
      RID="${2:-}"
      shift 2
      ;;
    --version)
      VERSION="${2:-}"
      shift 2
      ;;
    --bundle-version)
      BUNDLE_VERSION="${2:-}"
      shift 2
      ;;
    --output-dir)
      OUTPUT_ROOT="${2:-}"
      shift 2
      ;;
    --sign-identity)
      SIGN_IDENTITY="${2:-}"
      shift 2
      ;;
    --notarize)
      DO_NOTARIZE=1
      shift
      ;;
    --dmg)
      CREATE_DMG=1
      shift
      ;;
    --icns)
      ICNS_PATH="${2:-}"
      shift 2
      ;;
    -h|--help)
      echo "Usage: $0 [--rid osx-arm64|osx-x64] [--version <ver>] [--bundle-version <ver>] [--output-dir <dir>] [--sign-identity <id>] [--notarize] [--dmg] [--icns <path>]"
      exit 0
      ;;
    *)
      echo "Unknown argument: $1" >&2
      exit 1
      ;;
  esac
done

case "$RID" in
  osx-arm64)
    RUST_TARGET="aarch64-apple-darwin"
    ;;
  osx-x64)
    RUST_TARGET="x86_64-apple-darwin"
    ;;
  *)
    echo "Unsupported --rid: $RID (expected osx-arm64 or osx-x64)" >&2
    exit 1
    ;;
esac

if [[ -z "$BUNDLE_VERSION" ]]; then
  BUNDLE_VERSION="$VERSION"
fi

PUBLISH_DIR="$OUTPUT_ROOT/publish-$RID"
APP_BUNDLE="$OUTPUT_ROOT/$RID/PCL-MOON.app"
CONTENTS_DIR="$APP_BUNDLE/Contents"
MACOS_DIR="$CONTENTS_DIR/MacOS"
RESOURCES_DIR="$CONTENTS_DIR/Resources"
FRAMEWORKS_DIR="$CONTENTS_DIR/Frameworks"

rm -rf "$PUBLISH_DIR" "$APP_BUNDLE"
mkdir -p "$MACOS_DIR" "$RESOURCES_DIR" "$FRAMEWORKS_DIR"

echo "[publish] dotnet publish PCL.Mac ($RID)..."
dotnet publish "$REPO_ROOT/PCL.Mac/PCL.Mac.csproj" \
  -c Release \
  -r "$RID" \
  --self-contained true \
  -p:UseSharedCompilation=false \
  -o "$PUBLISH_DIR"

echo "[publish] Copying publish output to $MACOS_DIR..."
cp -R "$PUBLISH_DIR"/. "$MACOS_DIR/"
chmod +x "$MACOS_DIR/PCL.Mac"

NATIVE_CANDIDATES=(
  "$REPO_ROOT/native/pcl-native/target/universal-apple-darwin/release/libpcl_native.dylib"
  "$REPO_ROOT/native/pcl-native/target/$RUST_TARGET/release/libpcl_native.dylib"
  "$REPO_ROOT/native/pcl-native/target/release/libpcl_native.dylib"
)

for candidate in "${NATIVE_CANDIDATES[@]}"; do
  if [[ -f "$candidate" ]]; then
    cp -f "$candidate" "$MACOS_DIR/libpcl_native.dylib"
    chmod +x "$MACOS_DIR/libpcl_native.dylib"
    echo "[publish] Bundled native library: $candidate"
    break
  fi
done

if [[ -n "$ICNS_PATH" && -f "$ICNS_PATH" ]]; then
  cp -f "$ICNS_PATH" "$RESOURCES_DIR/PCL-MOON.icns"
elif [[ "$(uname -s)" == "Darwin" ]]; then
  echo "[publish] Generating .icns icon..."
  bash "$SCRIPT_DIR/generate-icns.sh" --output "$RESOURCES_DIR/PCL-MOON.icns"
fi

echo "[publish] Writing Info.plist..."
python3 - "$SCRIPT_DIR/Info.plist.template" "$CONTENTS_DIR/Info.plist" "$BUNDLE_VERSION" "$VERSION" <<'PY'
import sys
template_path, out_path, bundle_ver, short_ver = sys.argv[1:5]
with open(template_path, "r", encoding="utf-8") as f:
    content = f.read()
content = content.replace("__BUNDLE_VERSION__", bundle_ver).replace("__SHORT_VERSION__", short_ver)
with open(out_path, "w", encoding="utf-8", newline="\n") as f:
    f.write(content)
PY

printf 'APPL????' > "$CONTENTS_DIR/PkgInfo"

ENTITLEMENTS="$SCRIPT_DIR/entitlements.plist"
if [[ -n "$SIGN_IDENTITY" ]]; then
  echo "[codesign] Signing bundle with identity: $SIGN_IDENTITY"
  while IFS= read -r -d '' bin; do
    codesign --force --options runtime --timestamp --sign "$SIGN_IDENTITY" "$bin"
  done < <(find "$CONTENTS_DIR" -type f \( -name "*.dylib" -o -name "*.so" \) -print0)

  codesign --force --options runtime --entitlements "$ENTITLEMENTS" --timestamp --sign "$SIGN_IDENTITY" "$MACOS_DIR/PCL.Mac"
  codesign --force --deep --options runtime --entitlements "$ENTITLEMENTS" --timestamp --sign "$SIGN_IDENTITY" "$APP_BUNDLE"
  codesign --verify --deep --strict "$APP_BUNDLE"
fi

echo "[publish] Creating app archive..."
ARCHIVE_TAR="$OUTPUT_ROOT/PCL-MOON-${VERSION}-${RID}.app.tar.gz"
tar -C "$OUTPUT_ROOT/$RID" -czf "$ARCHIVE_TAR" "PCL-MOON.app"
shasum -a 256 "$ARCHIVE_TAR" > "${ARCHIVE_TAR}.sha256"

DMG_PATH=""
if [[ "$CREATE_DMG" -eq 1 ]]; then
  echo "[publish] Creating DMG..."
  DMG_STAGING="$(mktemp -d)"
  trap 'rm -rf "$DMG_STAGING"' EXIT
  cp -R "$APP_BUNDLE" "$DMG_STAGING/PCL-MOON.app"
  ln -s /Applications "$DMG_STAGING/Applications"
  DMG_PATH="$OUTPUT_ROOT/PCL-MOON-${VERSION}-${RID}.dmg"
  DMG_OK=0
  for attempt in 1 2 3; do
    rm -f "$DMG_PATH"
    if hdiutil create -volname "PCL-MOON" -fs HFS+ -srcfolder "$DMG_STAGING" -ov -format UDZO "$DMG_PATH"; then
      DMG_OK=1
      break
    fi
    echo "[publish] hdiutil attempt $attempt failed, retrying in 3s..." >&2
    sleep 3
  done
  if [[ "$DMG_OK" -ne 1 ]]; then
    echo "Error: hdiutil create failed after 3 attempts: $DMG_PATH" >&2
    exit 1
  fi
  if [[ -n "$SIGN_IDENTITY" ]]; then
    codesign --force --timestamp --sign "$SIGN_IDENTITY" "$DMG_PATH"
  fi
  shasum -a 256 "$DMG_PATH" > "${DMG_PATH}.sha256"
fi

if [[ "$DO_NOTARIZE" -eq 1 ]]; then
  NOTARY_TARGET="${DMG_PATH:-$ARCHIVE_TAR}"
  if [[ -n "${APPLE_NOTARY_KEYCHAIN_PROFILE:-}" ]]; then
    xcrun notarytool submit "$NOTARY_TARGET" --keychain-profile "$APPLE_NOTARY_KEYCHAIN_PROFILE" --wait
  elif [[ -n "${APPLE_ID:-}" && -n "${APPLE_TEAM_ID:-}" && -n "${APPLE_APP_SPECIFIC_PASSWORD:-}" ]]; then
    xcrun notarytool submit "$NOTARY_TARGET" \
      --apple-id "$APPLE_ID" \
      --team-id "$APPLE_TEAM_ID" \
      --password "$APPLE_APP_SPECIFIC_PASSWORD" \
      --wait
  else
    echo "Error: --notarize requires APPLE_NOTARY_KEYCHAIN_PROFILE or APPLE_ID/APPLE_TEAM_ID/APPLE_APP_SPECIFIC_PASSWORD." >&2
    exit 1
  fi

  xcrun stapler staple "$APP_BUNDLE"
  if [[ -n "$DMG_PATH" ]]; then
    xcrun stapler staple "$DMG_PATH"
    shasum -a 256 "$DMG_PATH" > "${DMG_PATH}.sha256"
  fi
fi

echo "[publish] Completed for $RID -> $APP_BUNDLE"
