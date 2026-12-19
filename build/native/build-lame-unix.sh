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

# LAME 3.100's export list names lame_init_old, which the library does not define.
# GNU ld ignores this, but the macOS linker fails with "Undefined symbols: _lame_init_old".
# Remove that one line from the export list (Homebrew applies the same fix).
if [ "$platform" = "macos" ] && grep -qx 'lame_init_old' "$source_dir/include/libmp3lame.sym"; then
    sed -i.bak '/^lame_init_old$/d' "$source_dir/include/libmp3lame.sym"
    echo "Removed lame_init_old from include/libmp3lame.sym for the macOS linker"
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
