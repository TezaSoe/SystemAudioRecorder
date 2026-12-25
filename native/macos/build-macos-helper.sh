#!/usr/bin/env bash
# Builds libsystemaudiorecording_macos.dylib, the native helper behind
# TezaSoe.SystemAudioRecording.Audio.MacOS. Run on macOS with the Xcode command line tools.
#
#   build-macos-helper.sh [arm64|x86_64] [output-dir]
#
# Source lives in native/macos; output goes to build/native/osx-arm64 (or osx-x64), which the app
# project bundles as runtimes/<rid>/native and which .gitignore excludes.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
ARCH="${1:-$(uname -m)}"
case "$ARCH" in
  arm64) RID="osx-arm64" ;;
  x86_64) RID="osx-x64" ;;
  *) echo "Unsupported architecture: $ARCH (expected arm64 or x86_64)" >&2; exit 2 ;;
esac
OUT="${2:-$ROOT/build/native/$RID}"
SRC_DIR="$ROOT/native/macos"
SDK="$(xcrun --sdk macosx --show-sdk-path)"
OUTPUT="$OUT/libsystemaudiorecording_macos.dylib"

# CoreAudio and AudioToolbox are weak-linked so the dylib still loads on macOS 13 and 14.0-14.1,
# where the process tap symbols do not exist; sar_tap_supported() then reports "not supported".
mkdir -p "$OUT"
rm -f "$OUTPUT"

xcrun --sdk macosx clang \
  -x objective-c -std=gnu11 -O2 -fPIC -fobjc-arc -fvisibility=default \
  -arch "$ARCH" -mmacosx-version-min=13.0 -isysroot "$SDK" \
  -Wall -Wextra -Wno-unused-parameter \
  -dynamiclib -o "$OUTPUT" "$SRC_DIR/SarMacAudio.m" \
  -framework Foundation -framework AppKit -framework AVFoundation -framework CoreFoundation \
  -weak_framework CoreAudio -weak_framework AudioToolbox \
  -Wl,-undefined,dynamic_lookup \
  -Wl,-install_name,@rpath/libsystemaudiorecording_macos.dylib

codesign --force --sign - "$OUTPUT"

BUILT="$(lipo -archs "$OUTPUT")"
if [ "$BUILT" != "$ARCH" ]; then
  echo "Architecture mismatch: expected $ARCH, built $BUILT" >&2
  exit 1
fi
echo "Built $OUTPUT ($BUILT)"
