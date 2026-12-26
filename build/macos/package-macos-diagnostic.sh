#!/usr/bin/env bash
# Packages the macOS diagnostic command-line tool as an ad-hoc signed .app bundle so it carries
# its own Info.plist privacy usage strings.
#
#   package-macos-diagnostic.sh <publish-dir> <rid> <output-dir> [version]
set -euo pipefail

if [ "$#" -lt 3 ] || [ "$#" -gt 4 ]; then
  echo "Usage: $0 <publish-dir> <rid> <output-dir> [version]" >&2
  exit 2
fi

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
PUBLISH_DIR="$1"
RID="$2"
OUTPUT_DIR="$3"
VERSION="${4:-$(bash "$ROOT/build/read-version.sh")}"
APP="$OUTPUT_DIR/System Audio Recorder Diagnostic.app"

"$ROOT/build/macos/package-macos-bundle.sh" \
  "$PUBLISH_DIR" "$RID" "$APP" "$ROOT/build/macos/Diagnostic-Info.plist" "SystemAudioRecording.MacOS.Diagnostic" "$VERSION"

bundled="$APP/Contents/MacOS/runtimes/$RID/native/libsystemaudiorecording_macos.dylib"
if [ ! -s "$bundled" ]; then
  echo "Missing bundled native helper: $bundled" >&2
  exit 1
fi

codesign --verify --deep --strict --verbose=2 "$APP"
echo "Packaged diagnostic app: $APP"
