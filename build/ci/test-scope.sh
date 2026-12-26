#!/usr/bin/env bash
# Tests for build/ci/scope.sh.
set -u

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
SOURCE="$ROOT/build/ci/scope.sh"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

passed=0
failed=0

run_case() {
  name="$1"
  expected_output="$2"
  input="$3"
  expect_warning="${4:-0}"

  stdout_file="$TMP/$name.out"
  stderr_file="$TMP/$name.err"
  printf '%s' "$input" | bash "$SOURCE" >"$stdout_file" 2>"$stderr_file"
  status=$?
  output="$(cat "$stdout_file")"
  stderr="$(cat "$stderr_file")"

  ok=1
  reason=""
  if [ "$status" -ne 0 ]; then
    ok=0
    reason="status=$status (expected 0)"
  fi
  if [ "$output" != "$expected_output" ]; then
    ok=0
    reason="$reason output='$output' (expected '$expected_output')"
  fi
  if [ "$expect_warning" -eq 1 ] && [ -z "$stderr" ]; then
    ok=0
    reason="$reason expected a warning on stderr"
  fi
  if [ "$expect_warning" -eq 0 ] && [ -n "$stderr" ]; then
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

run_case "docs_readme" "docs" "README.md
"
run_case "docs_folder" "docs" "docs/MACOS_MANUAL_TEST.md
"
run_case "docs_readme_and_folder" "docs" "README.md
docs/release-notes/1.0.0.md
"

run_case "no_macos_linux" "no-macos" "src/TezaSoe.SystemAudioRecording.Audio.Linux/Program.cs
"
run_case "no_macos_windows" "no-macos" "src/TezaSoe.SystemAudioRecording.Audio.Windows/Program.cs
"
run_case "no_macos_integration_tests" "no-macos" "tests/TezaSoe.SystemAudioRecording.Integration.Tests/IntegrationTests.cs
"
run_case "no_macos_windows_tests" "no-macos" "tests/TezaSoe.SystemAudioRecording.Audio.Windows.Tests/WindowsTests.cs
"

run_case "docs_with_linux" "no-macos" "README.md
docs/MACOS_MANUAL_TEST.md
src/TezaSoe.SystemAudioRecording.Audio.Linux/Program.cs
"
run_case "windows_with_docs" "no-macos" "docs/release-notes/1.0.0.md
src/TezaSoe.SystemAudioRecording.Audio.Windows/Program.cs
"

run_case "linux_with_core" "all" "src/TezaSoe.SystemAudioRecording.Audio.Linux/Program.cs
src/TezaSoe.SystemAudioRecording.Core/Program.cs
"
run_case "ci_workflow" "all" ".github/workflows/ci.yml
"
run_case "directory_build_props" "all" "Directory.Build.props
"
run_case "solution_file" "all" "SystemAudioRecorder.sln
"
run_case "license" "all" "LICENSE
"
run_case "third_party_notices" "all" "THIRD-PARTY-NOTICES.md
"
run_case "licenses_folder" "all" "licenses/LGPL-2.0.txt
"
run_case "unknown_file" "all" "some/unknown/file.txt
"

run_case "similar_linux_folder_name" "all" "src/TezaSoe.SystemAudioRecording.Audio.LinuxExtra/x.cs
"
run_case "similar_docs_folder_name" "all" "docs-old/x.md
"

run_case "spaces_non_ascii_docs" "docs" "docs/café notes/über.md
"
run_case "spaces_non_ascii_linux" "no-macos" "src/TezaSoe.SystemAudioRecording.Audio.Linux/café notes/über.cs
"

run_case "empty_input" "all" "" 1
run_case "blank_lines_only" "all" "

" 1
run_case "last_line_without_newline" "docs" "docs/a.md
README.md"
run_case "last_line_without_newline_no_macos" "no-macos" "src/TezaSoe.SystemAudioRecording.Audio.Linux/a.cs
docs/b.md"

echo "scope tests: $passed passed, $failed failed"
[ "$failed" -eq 0 ]
