#!/usr/bin/env bash
# Shared macOS .app bundling for the desktop app and the diagnostic tool.
#
#   package-macos-bundle.sh <publish-dir> <rid> <output.app> <plist-template> <executable-name> <version>
#
# Copies a self-contained publish output into Contents/MacOS, installs and validates Info.plist,
# checks every Mach-O file in the bundle has the expected architecture, ad-hoc signs the bundle
# and verifies the signature.
set -euo pipefail

if [ "$#" -ne 6 ]; then
  echo "Usage: $0 <publish-dir> <rid> <output.app> <plist-template> <executable-name> <version>" >&2
  exit 2
fi

PUBLISH_DIR="$1"
RID="$2"
OUTPUT_APP="$3"
PLIST_TEMPLATE="$4"
EXECUTABLE="$5"
VERSION="$6"

case "$RID" in
  osx-arm64) ARCH="arm64" ;;
  osx-x64) ARCH="x86_64" ;;
  *) echo "Unsupported RID: $RID (expected osx-arm64 or osx-x64)" >&2; exit 2 ;;
esac

test -d "$PUBLISH_DIR"
test -f "$PLIST_TEMPLATE"
test -x "$PUBLISH_DIR/$EXECUTABLE"
rm -rf "$OUTPUT_APP"
mkdir -p "$OUTPUT_APP/Contents/MacOS" "$OUTPUT_APP/Contents/Resources"
cp -R "$PUBLISH_DIR"/. "$OUTPUT_APP/Contents/MacOS/"
cp "$PLIST_TEMPLATE" "$OUTPUT_APP/Contents/Info.plist"

plutil -lint "$OUTPUT_APP/Contents/Info.plist"
plutil -replace CFBundleShortVersionString -string "$VERSION" "$OUTPUT_APP/Contents/Info.plist"
plutil -replace CFBundleVersion -string "$VERSION" "$OUTPUT_APP/Contents/Info.plist"

for key in CFBundleIdentifier CFBundleExecutable CFBundleName CFBundleDisplayName NSHighResolutionCapable \
           NSAudioCaptureUsageDescription NSMicrophoneUsageDescription; do
  value="$(/usr/libexec/PlistBuddy -c "Print :$key" "$OUTPUT_APP/Contents/Info.plist")"
  if [ -z "$value" ]; then
    echo "Info.plist is missing $key" >&2
    exit 1
  fi
done

PLIST_EXECUTABLE="$(/usr/libexec/PlistBuddy -c "Print :CFBundleExecutable" "$OUTPUT_APP/Contents/Info.plist")"
if [ "$PLIST_EXECUTABLE" != "$EXECUTABLE" ]; then
  echo "Info.plist CFBundleExecutable '$PLIST_EXECUTABLE' does not match '$EXECUTABLE'" >&2
  exit 1
fi

EXEC_PATH="$OUTPUT_APP/Contents/MacOS/$EXECUTABLE"
test -x "$EXEC_PATH"
EXEC_ARCHS="$(lipo -archs "$EXEC_PATH")"
if [ "$EXEC_ARCHS" != "$ARCH" ]; then
  echo "Executable architecture mismatch: expected $ARCH, got $EXEC_ARCHS" >&2
  exit 1
fi

MACHO_COUNT=0
while IFS= read -r -d '' file; do
  if file "$file" | grep -q "Mach-O"; then
    MACHO_COUNT=$((MACHO_COUNT + 1))
    file_archs="$(lipo -archs "$file" 2>/dev/null || true)"
    # Some third-party natives (SkiaSharp, HarfBuzzSharp from Avalonia) ship as universal
    # binaries ("x86_64 arm64"). They run fine, so accept any file that contains our architecture.
    case " $file_archs " in
      *" $ARCH "*) ;;
      *)
        echo "Architecture mismatch in $file: expected $ARCH, got '$file_archs'" >&2
        exit 1
        ;;
    esac
    if [ "$file_archs" != "$ARCH" ]; then
      echo "Note: $(basename "$file") is a universal binary ($file_archs)"
    fi
  fi
done < <(find "$OUTPUT_APP" -type f -print0)
if [ "$MACHO_COUNT" -eq 0 ]; then
  echo "No Mach-O files found in $OUTPUT_APP" >&2
  exit 1
fi

codesign --force --deep --sign - "$OUTPUT_APP"
codesign --verify --deep --strict --verbose=2 "$OUTPUT_APP"

echo "Bundle ready: $OUTPUT_APP ($MACHO_COUNT Mach-O files, $ARCH, version $VERSION)"
