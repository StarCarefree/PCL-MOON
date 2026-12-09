#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
NATIVE_DIR="$REPO_ROOT/native/pcl-native"

ARCH="universal"
ENSURE_TARGETS=1

while [[ $# -gt 0 ]]; do
  case "$1" in
    --arch)
      ARCH="${2:-}"
      shift 2
      ;;
    --no-rustup)
      ENSURE_TARGETS=0
      shift
      ;;
    -h|--help)
      echo "Usage: $0 [--arch arm64|x64|universal] [--no-rustup]"
      exit 0
      ;;
    *)
      echo "Unknown argument: $1" >&2
      exit 1
      ;;
  esac
done

if [[ "$(uname -s)" != "Darwin" ]]; then
  echo "Warning: build-pcl-native.sh targets macOS toolchains (current: $(uname -s))." >&2
fi

if ! command -v cargo >/dev/null 2>&1; then
  echo "Error: cargo is required to build pcl-native." >&2
  exit 1
fi

ensure_target() {
  local target="$1"
  if [[ "$ENSURE_TARGETS" -eq 1 ]] && command -v rustup >/dev/null 2>&1; then
    rustup target add "$target"
  fi
}

build_target() {
  local target="$1"
  ensure_target "$target"
  echo "[pcl-native] Building $target..."
  cargo build --manifest-path "$NATIVE_DIR/Cargo.toml" --release --target "$target"
}

case "$ARCH" in
  arm64)
    build_target "aarch64-apple-darwin"
    ;;
  x64)
    build_target "x86_64-apple-darwin"
    ;;
  universal)
    build_target "aarch64-apple-darwin"
    build_target "x86_64-apple-darwin"
    ARM_DYLIB="$NATIVE_DIR/target/aarch64-apple-darwin/release/libpcl_native.dylib"
    X64_DYLIB="$NATIVE_DIR/target/x86_64-apple-darwin/release/libpcl_native.dylib"
    OUT_DIR="$NATIVE_DIR/target/universal-apple-darwin/release"
    OUT_DYLIB="$OUT_DIR/libpcl_native.dylib"
    mkdir -p "$OUT_DIR"
    lipo -create "$ARM_DYLIB" "$X64_DYLIB" -output "$OUT_DYLIB"
    echo "[pcl-native] Universal binary created: $OUT_DYLIB"
    lipo -info "$OUT_DYLIB" || true
    ;;
  *)
    echo "Unsupported --arch value: $ARCH (expected arm64, x64, or universal)" >&2
    exit 1
    ;;
esac
