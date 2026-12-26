#!/usr/bin/env bash
# Prints the application version from Directory.Build.props at the repository root.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PROPS="$SCRIPT_DIR/../Directory.Build.props"

if [ ! -f "$PROPS" ]; then
  echo "read-version.sh: $PROPS not found" >&2
  exit 1
fi

matches="$(grep -o '<Version>[^<]*</Version>' "$PROPS" || true)"
if [ -z "$matches" ]; then
  echo "read-version.sh: no <Version> element found in $PROPS" >&2
  exit 1
fi

count="$(printf '%s\n' "$matches" | grep -c .)"
if [ "$count" -ne 1 ]; then
  echo "read-version.sh: expected exactly one <Version> element in $PROPS, found $count" >&2
  exit 1
fi

version="$(printf '%s\n' "$matches" | sed -n 's/^<Version>\(.*\)<\/Version>$/\1/p')"
form='^[0-9]+\.[0-9]+\.[0-9]+$'
if [[ ! "$version" =~ $form ]]; then
  echo "read-version.sh: <Version> must be X.Y.Z with digits only, got '$version' in $PROPS" >&2
  exit 1
fi

printf '%s\n' "$version"
