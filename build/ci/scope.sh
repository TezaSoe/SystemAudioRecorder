#!/usr/bin/env bash
# Classifies changed paths read from standard input (one per line) as
# docs, no-macos or all. Prints the scope; warns on stderr when there are no paths.
set -u

paths=()
while IFS= read -r line || [ -n "$line" ]; do
  [ -n "$line" ] || continue
  paths+=("$line")
done

if [ "${#paths[@]}" -eq 0 ]; then
  echo "Warning: no changed paths; using scope all" >&2
  echo "all"
  exit 0
fi

is_doc() {
  case "$1" in
    README.md|docs/*) return 0 ;;
    *) return 1 ;;
  esac
}

is_no_macos_path() {
  case "$1" in
    src/TezaSoe.SystemAudioRecording.Audio.Linux/*|\
    src/TezaSoe.SystemAudioRecording.Audio.Windows/*|\
    tests/TezaSoe.SystemAudioRecording.Integration.Tests/*|\
    tests/TezaSoe.SystemAudioRecording.Audio.Windows.Tests/*) return 0 ;;
    *) return 1 ;;
  esac
}

scope="docs"
for path in "${paths[@]}"; do
  if is_doc "$path"; then
    continue
  fi
  if is_no_macos_path "$path"; then
    scope="no-macos"
    continue
  fi
  echo "all"
  exit 0
done

echo "$scope"
