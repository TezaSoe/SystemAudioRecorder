#!/usr/bin/env bash
set -euo pipefail

if [ "$#" -ne 3 ]; then
    echo "Usage: $0 <lame-source-dir> <output-dir> <linux|macos>" >&2
    exit 2
fi

source_dir="$(cd "$1" && pwd)"
mkdir -p "$2"
output_dir="$(cd "$2" && pwd)"
platform="$3"
jobs="${LAME_BUILD_JOBS:-$(getconf _NPROCESSORS_ONLN 2>/dev/null || echo 2)}"

case "$platform" in
    linux) library_name="libmp3lame.so.0" ;;
    macos) library_name="libmp3lame.dylib" ;;
    *)
        echo "Unsupported platform: $platform" >&2
        exit 2
        ;;
esac

# LAME 3.100's export list (include/libmp3lame.sym) names symbols that this build does not define:
# lame_init_old (never implemented) and, because of --disable-decoder, the hip_* and lame_decode*
# decoder functions. GNU ld ignores unknown exports, but the macOS linker fails with
# "Undefined symbols". Remove exactly those names from the export list on macOS.
# The app decodes MP3 with a managed decoder, so it does not use LAME's decoder.
if [ "$platform" = "macos" ]; then
    sym="$source_dir/include/libmp3lame.sym"
    sed -i.bak -E '/^(lame_init_old|hip_[A-Za-z0-9_]+|lame_decode[A-Za-z0-9_]*)$/d' "$sym"
    echo "Trimmed undefined exports from include/libmp3lame.sym for the macOS linker:"
    diff "$sym.bak" "$sym" || true
fi

build_dir="$(mktemp -d "${TMPDIR:-/tmp}/lame-build.XXXXXX")"
trap 'rm -rf "$build_dir"' EXIT

cd "$build_dir"
"$source_dir/configure" \
    --prefix="$build_dir/install" \
    --enable-shared \
    --disable-static \
    --disable-frontend \
    --disable-decoder \
    --disable-mp3x

make -j"$jobs"
make install

built_library="$(find "$build_dir/install" -type f \( -name 'libmp3lame*.so*' -o -name 'libmp3lame*.dylib' \) | head -n 1)"
if [ -z "$built_library" ]; then
    echo "The LAME build did not produce a shared library." >&2
    exit 1
fi

cp -L "$built_library" "$output_dir/$library_name"
chmod 755 "$output_dir/$library_name"

if [ "$platform" = "macos" ]; then
    install_name_tool -id "@rpath/$library_name" "$output_dir/$library_name"
fi

echo "Built $output_dir/$library_name from LAME source at $source_dir"
