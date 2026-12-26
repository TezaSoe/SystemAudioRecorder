#!/usr/bin/env bash
# Packages the self-contained publish output of SystemAudioRecorder.App as an ad-hoc signed
# "System Audio Recorder.app" bundle.
#
#   package-macos-app.sh <publish-dir> <rid> <output-dir> [version]
#
# Produces <output-dir>/System Audio Recorder.app and checks that the Info.plist usage strings,
# the macOS audio helper and libmp3lame are present and built for the right architecture.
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
APP="$OUTPUT_DIR/System Audio Recorder.app"

"$ROOT/build/macos/package-macos-bundle.sh" \
  "$PUBLISH_DIR" "$RID" "$APP" "$ROOT/build/macos/Info.plist" "SystemAudioRecorder" "$VERSION"

cp "$ROOT/LICENSE" "$APP/Contents/Resources/LICENSE"
cp "$ROOT/THIRD-PARTY-NOTICES.md" "$APP/Contents/Resources/THIRD-PARTY-NOTICES.md"

for library in libsystemaudiorecording_macos.dylib libmp3lame.dylib; do
  bundled="$APP/Contents/MacOS/runtimes/$RID/native/$library"
  if [ ! -s "$bundled" ]; then
    echo "Missing bundled native library: $bundled" >&2
    exit 1
  fi
  # Libraries we build ourselves must be exactly the target architecture, not universal.
  case "$RID" in osx-arm64) expected="arm64" ;; *) expected="x86_64" ;; esac
  actual="$(lipo -archs "$bundled")"
  if [ "$actual" != "$expected" ]; then
    echo "$library must be built for $expected only, got '$actual'" >&2
    exit 1
  fi
  echo "Bundled $library ($(wc -c < "$bundled" | tr -d ' ') bytes, $actual)"
done

# LICENSE and THIRD-PARTY-NOTICES.md were added after package-macos-bundle.sh signed the bundle,
# so sign it again; otherwise verification fails with "a sealed resource is missing or invalid".
codesign --force --deep --sign - "$APP"
codesign --verify --deep --strict --verbose=2 "$APP"
echo "Packaged app: $APP"
