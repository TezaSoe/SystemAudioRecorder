#!/usr/bin/env bash
# Builds SarMacAudio.m with AddressSanitizer and runs tests/SarMacAudioTest.m on macOS.
#
#   run-native-asan-test.sh
#
# Ring push/pop wrap-around and the device observer always run. Tap/microphone
# create/start/stop/destroy cycles run only when the runner has a usable device and permission;
# the test prints SKIP for those instead of failing.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
SRC_DIR="$ROOT/native/macos"
SDK="$(xcrun --sdk macosx --show-sdk-path)"
BUILD_DIR="$(mktemp -d)"
trap 'rm -rf "$BUILD_DIR"' EXIT
BIN="$BUILD_DIR/sar_mac_audio_asan_test"

xcrun --sdk macosx clang \
  -x objective-c -std=gnu11 -O1 -g -fno-omit-frame-pointer \
  -fsanitize=address -fobjc-arc \
  -mmacosx-version-min=13.0 -isysroot "$SDK" \
  -Wall -Wextra -Wno-unused-parameter \
  -o "$BIN" "$SRC_DIR/tests/SarMacAudioTest.m" \
  -framework Foundation -framework AppKit -framework AVFoundation -framework CoreFoundation \
  -weak_framework CoreAudio -weak_framework AudioToolbox \
  -Wl,-undefined,dynamic_lookup

ASAN_OPTIONS="detect_leaks=0:halt_on_error=1:abort_on_error=1" "$BIN"
