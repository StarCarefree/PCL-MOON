#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"

INPUT_PNG="$REPO_ROOT/Plain Craft Launcher 2/Images/icon.png"
OUTPUT_ICNS="$REPO_ROOT/artifacts/mac/PCL-MOON.icns"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --input)
      INPUT_PNG="${2:-}"
      shift 2
      ;;
    --output)
      OUTPUT_ICNS="${2:-}"
      shift 2
      ;;
    -h|--help)
      echo "Usage: $0 [--input <png>] [--output <icns>]"
      exit 0
      ;;
    *)
      echo "Unknown argument: $1" >&2
      exit 1
      ;;
  esac
done

if [[ ! -f "$INPUT_PNG" ]]; then
  echo "Error: source icon not found: $INPUT_PNG" >&2
  exit 1
fi

if ! command -v sips >/dev/null 2>&1 || ! command -v iconutil >/dev/null 2>&1; then
  echo "Error: sips and iconutil are required on macOS to generate .icns." >&2
  exit 1
fi

WORK_DIR="$(mktemp -d)"
cleanup() {
  rm -rf "$WORK_DIR"
}
trap cleanup EXIT

ICONSET_DIR="$WORK_DIR/PCL-MOON.iconset"
mkdir -p "$ICONSET_DIR" "$(dirname "$OUTPUT_ICNS")"

render_size() {
  local px="$1"
  local name="$2"
  sips -s format png -z "$px" "$px" "$INPUT_PNG" --out "$ICONSET_DIR/$name" >/dev/null
}

render_size 16 "icon_16x16.png"
render_size 32 "icon_16x16@2x.png"
render_size 32 "icon_32x32.png"
render_size 64 "icon_32x32@2x.png"
render_size 128 "icon_128x128.png"
render_size 256 "icon_128x128@2x.png"
render_size 256 "icon_256x256.png"
render_size 512 "icon_256x256@2x.png"
render_size 512 "icon_512x512.png"
render_size 1024 "icon_512x512@2x.png"

iconutil -c icns "$ICONSET_DIR" -o "$OUTPUT_ICNS"
echo "[icns] Generated: $OUTPUT_ICNS"
