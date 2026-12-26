#!/usr/bin/env bash
# Tests for build/release/draft-release.sh using a fake gh on PATH.
set -u

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
DRAFT="$ROOT/build/release/draft-release.sh"
ORIG_PATH="$PATH"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

passed=0
failed=0

fake_gh="$TMP/fake-gh"
cat > "$fake_gh" <<'EOF'
#!/usr/bin/env bash
set -u
log="$FAKE_GH_DIR/calls.log"
{
  printf 'CALL'
  for arg in "$@"; do
    printf '\t%s' "$arg"
  done
  printf '\n'
} >> "$log"

if [ "${1:-}" = "api" ]; then
  if [ -f "$FAKE_GH_DIR/fail_list" ]; then
    echo "fake gh: list failed" >&2
    exit 1
  fi
  cat "$FAKE_GH_DIR/releases.ndjson"
  exit 0
fi

if [ "${1:-}" = "release" ] && [ "${2:-}" = "create" ]; then
  if [ -f "$FAKE_GH_DIR/fail_create" ]; then
    echo "fake gh: create failed" >&2
    exit 1
  fi
  exit 0
fi

if [ "${1:-}" = "release" ] && [ "${2:-}" = "upload" ]; then
  if [ -f "$FAKE_GH_DIR/fail_upload" ]; then
    echo "fake gh: upload failed" >&2
    exit 1
  fi
  exit 0
fi

echo "fake gh: unexpected call: $*" >&2
exit 99
EOF
chmod +x "$fake_gh"

API_LINE=$'CALL\tapi\t--paginate\t--jq\t.[]\trepos/{owner}/{repo}/releases'

new_case() {
  case_dir="$TMP/$1"
  mkdir -p "$case_dir/bin"
  cp "$fake_gh" "$case_dir/bin/gh"
  chmod +x "$case_dir/bin/gh"
  : > "$case_dir/calls.log"
  : > "$case_dir/releases.ndjson"
  printf '# Release 2.0.0\n\nNotes.\n' > "$case_dir/notes.md"
  printf 'one' > "$case_dir/file-one.zip"
  printf 'two' > "$case_dir/file-two.zip"
}

run_draft() {
  case_dir="$1"
  shift
  ( cd "$case_dir" && PATH="$case_dir/bin:$ORIG_PATH" FAKE_GH_DIR="$case_dir" \
      bash "$DRAFT" "$@" > stdout 2> stderr )
  status=$?
}

call_count() {
  if [ -s "$1" ]; then
    wc -l < "$1" | tr -d ' '
  else
    echo 0
  fi
}

record_pass() {
  passed=$((passed + 1))
  echo "PASS $1"
}

record_fail() {
  failed=$((failed + 1))
  echo "FAIL $1: $2"
}

assert_status() {
  if [ "$status" -eq "$2" ]; then
    record_pass "$1"
  else
    record_fail "$1" "exit status $status, expected $2 (stderr: $(cat "$case_dir/stderr"))"
  fi
}

assert_call_count() {
  actual="$(call_count "$case_dir/calls.log")"
  if [ "$actual" -eq "$2" ]; then
    record_pass "$1"
  else
    record_fail "$1" "$actual gh calls, expected $2; calls: $(cat "$case_dir/calls.log")"
  fi
}

assert_log_line() {
  if grep -Fxq -- "$2" "$case_dir/calls.log"; then
    record_pass "$1"
  else
    record_fail "$1" "missing call line: $2; calls: $(cat "$case_dir/calls.log")"
  fi
}

assert_no_call() {
  if grep -Fq -- "$2" "$case_dir/calls.log"; then
    record_fail "$1" "unexpected gh call containing: $2; calls: $(cat "$case_dir/calls.log")"
  else
    record_pass "$1"
  fi
}

assert_stderr_contains() {
  if grep -Fq -- "$2" "$case_dir/stderr"; then
    record_pass "$1"
  else
    record_fail "$1" "stderr does not contain '$2': $(cat "$case_dir/stderr")"
  fi
}

# 1. No release: create a draft with the title, notes file and all files.
new_case no-release
run_draft "$case_dir" v2.0.0 notes.md file-one.zip file-two.zip
assert_status "no release: exit 0" 0
assert_call_count "no release: only list and create" 2
assert_log_line "no release: lists releases" "$API_LINE"
assert_log_line "no release: creates draft" \
  $'CALL\trelease\tcreate\tv2.0.0\tfile-one.zip\tfile-two.zip\t--draft\t--verify-tag\t--title\tSystem Audio Recorder 2.0.0\t--notes-file\tnotes.md'
assert_no_call "no release: no upload" "release	upload"

# 2. One draft: upload files with --clobber and keep title and notes untouched.
new_case one-draft
printf '%s\n' '{"tag_name":"v2.0.0","draft":true,"assets":[]}' > "$case_dir/releases.ndjson"
run_draft "$case_dir" v2.0.0 notes.md file-one.zip file-two.zip
assert_status "one draft: exit 0" 0
assert_call_count "one draft: only list and upload" 2
assert_log_line "one draft: lists releases" "$API_LINE"
assert_log_line "one draft: uploads with clobber" \
  $'CALL\trelease\tupload\tv2.0.0\tfile-one.zip\tfile-two.zip\t--clobber'
assert_no_call "one draft: does not create" "release	create"
assert_no_call "one draft: does not edit" "release	edit"

# 3. Already published: fail and change nothing.
new_case published
printf '%s\n' '{"tag_name":"v2.0.0","draft":false,"assets":[{"name":"file-one.zip"}]}' > "$case_dir/releases.ndjson"
run_draft "$case_dir" v2.0.0 notes.md file-one.zip file-two.zip
assert_status "published: exit 1" 1
assert_call_count "published: only lists releases" 1
assert_log_line "published: lists releases" "$API_LINE"
assert_no_call "published: no upload" "release	upload"
assert_no_call "published: no create" "release	create"

# 4. Two drafts for the tag: fail and change nothing.
new_case two-drafts
printf '%s\n%s\n' \
  '{"tag_name":"v2.0.0","draft":true,"assets":[]}' \
  '{"tag_name":"v2.0.0","draft":true,"assets":[]}' > "$case_dir/releases.ndjson"
run_draft "$case_dir" v2.0.0 notes.md file-one.zip file-two.zip
assert_status "two drafts: exit 1" 1
assert_call_count "two drafts: only lists releases" 1
assert_log_line "two drafts: lists releases" "$API_LINE"
assert_no_call "two drafts: no upload" "release	upload"
assert_no_call "two drafts: no create" "release	create"

# 5. Listing fails: stop with an error and never treat it as no release.
new_case list-fails
touch "$case_dir/fail_list"
run_draft "$case_dir" v2.0.0 notes.md file-one.zip file-two.zip
assert_status "list fails: exit 1" 1
assert_call_count "list fails: only lists releases" 1
assert_log_line "list fails: lists releases" "$API_LINE"
assert_no_call "list fails: no create" "release	create"
assert_no_call "list fails: no upload" "release	upload"

# 6. A release file is missing: fail before calling gh.
new_case missing-file
run_draft "$case_dir" v2.0.0 notes.md file-one.zip missing.zip
assert_status "missing file: exit 1" 1
assert_call_count "missing file: no gh calls" 0

# 7. Upload fails: exit non-zero, no create or other change.
new_case upload-fails
printf '%s\n' '{"tag_name":"v2.0.0","draft":true,"assets":[]}' > "$case_dir/releases.ndjson"
touch "$case_dir/fail_upload"
run_draft "$case_dir" v2.0.0 notes.md file-one.zip file-two.zip
assert_status "upload fails: exit 1" 1
assert_call_count "upload fails: list and upload only" 2
assert_log_line "upload fails: lists releases" "$API_LINE"
assert_log_line "upload fails: uploads with clobber" \
  $'CALL\trelease\tupload\tv2.0.0\tfile-one.zip\tfile-two.zip\t--clobber'
assert_no_call "upload fails: no create" "release	create"

# 8. Three files instead of two: any number of files is accepted.
new_case three-files
printf 'three' > "$case_dir/file-three.zip"
run_draft "$case_dir" v2.0.0 notes.md file-one.zip file-two.zip file-three.zip
assert_status "three files: exit 0" 0
assert_call_count "three files: only list and create" 2
assert_log_line "three files: creates with all three" \
  $'CALL\trelease\tcreate\tv2.0.0\tfile-one.zip\tfile-two.zip\tfile-three.zip\t--draft\t--verify-tag\t--title\tSystem Audio Recorder 2.0.0\t--notes-file\tnotes.md'

# 9. Draft holds an extra file: keep it, warn with its name, and upload the rest.
new_case draft-extra
printf '%s\n' '{"tag_name":"v2.0.0","draft":true,"assets":[{"name":"old-extra.zip"},{"name":"file-one.zip"}]}' > "$case_dir/releases.ndjson"
run_draft "$case_dir" v2.0.0 notes.md file-one.zip file-two.zip
assert_status "draft extra: exit 0" 0
assert_call_count "draft extra: only list and upload" 2
assert_log_line "draft extra: uploads with clobber" \
  $'CALL\trelease\tupload\tv2.0.0\tfile-one.zip\tfile-two.zip\t--clobber'
assert_stderr_contains "draft extra: warns about extra file" "old-extra.zip"
assert_no_call "draft extra: does not delete" "delete"
assert_no_call "draft extra: does not edit" "release	edit"

echo "draft-release tests: $passed passed, $failed failed"
[ "$failed" -eq 0 ]
