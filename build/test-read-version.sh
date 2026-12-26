#!/usr/bin/env bash
# Tests for build/read-version.sh.
set -u

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SOURCE="$ROOT/build/read-version.sh"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

passed=0
failed=0

run_case() {
  name="$1"
  expected_status="$2"
  expected_output="$3"
  props_content="$4"

  case_dir="$TMP/$name"
  mkdir -p "$case_dir/build"
  cp "$SOURCE" "$case_dir/build/read-version.sh"
  if [ "$props_content" = "__MISSING__" ]; then
    rm -f "$case_dir/Directory.Build.props"
  else
    printf '%s\n' "$props_content" > "$case_dir/Directory.Build.props"
  fi

  output="$(bash "$case_dir/build/read-version.sh" 2>"$case_dir/stderr")"
  status=$?
  stderr="$(cat "$case_dir/stderr")"

  ok=1
  reason=""
  if [ "$status" -ne "$expected_status" ]; then
    ok=0
    reason="status=$status (expected $expected_status)"
  fi
  if [ -n "$expected_output" ] && [ "$output" != "$expected_output" ]; then
    ok=0
    reason="$reason output='$output' (expected '$expected_output')"
  fi
  if [ "$expected_status" -ne 0 ] && [ -z "$stderr" ]; then
    ok=0
    reason="$reason expected an error message on stderr"
  fi
  if [ "$expected_status" -eq 0 ] && [ -n "$stderr" ]; then
    ok=0
    reason="$reason unexpected stderr: $stderr"
  fi

  if [ "$ok" -eq 1 ]; then
    passed=$((passed + 1))
    echo "PASS $name"
  else
    failed=$((failed + 1))
    echo "FAIL $name: $reason"
  fi
}

VALID_PROPS='<Project>
  <PropertyGroup>
    <Version>2.3.4</Version>
    <AssemblyVersion>$(Version).0</AssemblyVersion>
    <FileVersion>$(Version).0</FileVersion>
  </PropertyGroup>
</Project>'

MISSING_PROPS='<Project>
  <PropertyGroup>
    <AssemblyVersion>1.0.0.0</AssemblyVersion>
    <FileVersion>1.0.0.0</FileVersion>
  </PropertyGroup>
</Project>'

TWO_VERSIONS_PROPS='<Project>
  <PropertyGroup>
    <Version>2.3.4</Version>
    <Version>2.3.5</Version>
  </PropertyGroup>
</Project>'

WRONG_TWO_PARTS='<Project><PropertyGroup><Version>1.0</Version></PropertyGroup></Project>'
WRONG_SUFFIX='<Project><PropertyGroup><Version>1.0.0-beta</Version></PropertyGroup></Project>'
WRONG_FOUR_PARTS='<Project><PropertyGroup><Version>1.0.0.0</Version></PropertyGroup></Project>'

run_case "valid" 0 "2.3.4" "$VALID_PROPS"
run_case "missing_version" 1 "" "$MISSING_PROPS"
run_case "missing_file" 1 "" "__MISSING__"
run_case "two_versions" 1 "" "$TWO_VERSIONS_PROPS"
run_case "wrong_form_two_parts" 1 "" "$WRONG_TWO_PARTS"
run_case "wrong_form_suffix" 1 "" "$WRONG_SUFFIX"
run_case "wrong_form_four_parts" 1 "" "$WRONG_FOUR_PARTS"

echo "read-version tests: $passed passed, $failed failed"
[ "$failed" -eq 0 ]
