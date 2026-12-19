#!/usr/bin/env bash
set -euo pipefail

source_url="${LAME_URL:-https://downloads.sourceforge.net/project/lame/lame/3.100/lame-3.100.tar.gz}"
expected_sha256="${LAME_SHA256:-ddfe36cab873794038ae2c1210557ad34857a4b6bdc515785d1da9e175b1da1e}"
version="${LAME_VERSION:-3.100}"
destination="${1:-.lame-src}"

archive="$destination/lame-$version.tar.gz"
source_dir="$destination/lame-$version"

mkdir -p "$destination"
if [ ! -f "$archive" ]; then
    curl --fail --location --retry 3 --output "$archive" "$source_url"
fi

if command -v sha256sum >/dev/null 2>&1; then
    actual_sha256="$(sha256sum "$archive" | awk '{print $1}')"
else
    actual_sha256="$(shasum -a 256 "$archive" | awk '{print $1}')"
fi

if [ "$actual_sha256" != "$expected_sha256" ]; then
    echo "LAME $version checksum mismatch: expected $expected_sha256, got $actual_sha256" >&2
    exit 1
fi

if [ ! -d "$source_dir" ]; then
    tar -xzf "$archive" -C "$destination"
fi

echo "Verified LAME $version source ($actual_sha256) at $source_dir"
