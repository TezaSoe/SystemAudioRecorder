#!/usr/bin/env bash
# Creates or updates a draft GitHub release for a version tag.
#
#   draft-release.sh <tag> <release-notes-file> <file> [<file> ...]
#
# Never publishes a release and never creates, moves or deletes a tag.
set -euo pipefail

if [ "$#" -lt 3 ]; then
  echo "Usage: $0 <tag> <release-notes-file> <file> [<file> ...]" >&2
  exit 2
fi

TAG="$1"
NOTES_FILE="$2"
shift 2
FILES=("$@")

if [ -z "$TAG" ]; then
  echo "draft-release.sh: tag must not be empty" >&2
  exit 2
fi

if [ ! -f "$NOTES_FILE" ] || [ ! -s "$NOTES_FILE" ]; then
  echo "draft-release.sh: release notes file is missing or empty: $NOTES_FILE" >&2
  exit 1
fi

for file in "${FILES[@]}"; do
  if [ ! -f "$file" ] || [ ! -s "$file" ]; then
    echo "draft-release.sh: release file is missing or empty: $file" >&2
    exit 1
  fi
done

if ! releases_raw="$(gh api --paginate --jq '.[]' "repos/{owner}/{repo}/releases")"; then
  echo "draft-release.sh: failed to list releases for $TAG" >&2
  exit 1
fi

if ! counts="$(printf '%s' "$releases_raw" | jq -rs --arg tag "$TAG" '
  map(select(.tag_name == $tag)) as $m |
  [($m | length), ($m | map(select(.draft == true)) | length)] | @tsv
')"; then
  echo "draft-release.sh: could not parse release listing" >&2
  exit 1
fi

IFS=$'\t' read -r total drafts <<< "$counts"

if [ "$total" -gt 1 ]; then
  echo "draft-release.sh: found $total releases for tag $TAG; refusing to change anything" >&2
  exit 1
fi

if [ "$total" -eq 0 ]; then
  VERSION="${TAG#v}"
  gh release create "$TAG" "${FILES[@]}" \
    --draft --verify-tag \
    --title "System Audio Recorder $VERSION" \
    --notes-file "$NOTES_FILE"
  exit 0
fi

if [ "$drafts" -ne 1 ]; then
  echo "draft-release.sh: release for tag $TAG is already published; refusing to change anything" >&2
  exit 1
fi

if ! asset_names="$(printf '%s' "$releases_raw" | jq -rs --arg tag "$TAG" '
  map(select(.tag_name == $tag)) | .[0].assets // [] | .[].name
')"; then
  echo "draft-release.sh: could not parse assets of the draft release for $TAG" >&2
  exit 1
fi

while IFS= read -r asset; do
  [ -n "$asset" ] || continue
  keep=0
  for file in "${FILES[@]}"; do
    if [ "$asset" = "$(basename "$file")" ]; then
      keep=1
      break
    fi
  done
  if [ "$keep" -eq 0 ]; then
    echo "draft-release.sh: warning: draft release $TAG also contains file not in this release: $asset" >&2
  fi
done <<< "$asset_names"

gh release upload "$TAG" "${FILES[@]}" --clobber
