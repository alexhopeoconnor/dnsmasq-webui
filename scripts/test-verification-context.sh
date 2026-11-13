#!/usr/bin/env sh
# Focused regression for scripts/record-verification-context.sh.
#
# This test never builds or runs .NET code and never talks to Docker. It uses a
# disposable shared clone of this checkout under the system temp directory so clean/dirty
# provenance is exercised against real git objects without creating a commit, changing
# signing configuration, or touching this working tree.
set -eu

SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
HELPER="$SCRIPT_DIR/record-verification-context.sh"

# Match the delivery-test convention so the helper can also be exercised under dash or
# BusyBox ash without changing the caller.
if [ -n "${TEST_SHELL:-}" ] && [ "${VERIFICATION_CONTEXT_TEST_REEXEC:-0}" != 1 ]; then
  if [ -n "${TEST_SHELL_ARG:-}" ]; then
    VERIFICATION_CONTEXT_TEST_REEXEC=1 exec "$TEST_SHELL" "$TEST_SHELL_ARG" "$0" "$@"
  fi
  VERIFICATION_CONTEXT_TEST_REEXEC=1 exec "$TEST_SHELL" "$0" "$@"
fi

fail() {
  printf '%s\n' "test-verification-context: $*" >&2
  exit 1
}

assert_contains() {
  haystack=$1
  needle=$2
  printf '%s' "$haystack" | grep -F -- "$needle" >/dev/null 2>&1 || \
    fail "expected output to contain: $needle"
}

assert_file_contains() {
  file=$1
  needle=$2
  grep -F -- "$needle" "$file" >/dev/null 2>&1 || \
    fail "expected $file to contain: $needle"
}

assert_secret_absent() {
  directory=$1
  secret=$2
  if grep -R -F -- "$secret" "$directory" >/dev/null 2>&1; then
    fail "evidence leaked a secret value: $secret"
  fi
}

single_check_dir() {
  artifact_root=$1
  check_name=$2
  set -- "$artifact_root/$check_name."*
  [ $# -eq 1 ] && [ -d "$1" ] || fail "expected exactly one $check_name evidence directory beneath $artifact_root"
  printf '%s\n' "$1"
}

TMP_ROOT=$(mktemp -d "${TMPDIR:-/tmp}/dnsmasq-webui-verification-context.XXXXXX")
trap 'rm -rf "$TMP_ROOT"' EXIT HUP INT TERM

REPO="$TMP_ROOT/repo"
ARTIFACTS="$TMP_ROOT/artifacts"
SOURCE_REPO=$(git -C "$SCRIPT_DIR/.." rev-parse --show-toplevel 2>/dev/null) || \
  fail 'this regression requires a git checkout'
# A shared clone reuses the existing objects and checks out the existing HEAD. It never
# creates a commit and never changes signing configuration.
git clone --shared --quiet "$SOURCE_REPO" "$REPO" || \
  fail 'could not create the disposable provenance clone'

# Keep an environment value that must never appear in recorded evidence.
VERIFICATION_TEST_HIDDEN_SECRET='hidden-env-value'
export VERIFICATION_TEST_HIDDEN_SECRET

cd "$TMP_ROOT"

status=0
output=$(
  "$HELPER" --artifacts "$ARTIFACTS" --check clean-check --label 'clean invocation' \
    --source-root "$REPO" --output 'reports/unit results.trx' -- \
    sh -c 'printf helper-stdout; printf helper-stderr >&2; exit 0' 2>&1
) || status=$?
[ "$status" -eq 0 ] || fail "clean invocation returned $status"
assert_contains "$output" 'helper-stdout'
assert_contains "$output" 'helper-stderr'

clean_dir=$(single_check_dir "$ARTIFACTS" clean-check)
assert_file_contains "$clean_dir/exit-status.txt" '0'
assert_file_contains "$clean_dir/context.txt" 'exit-status: 0'
assert_file_contains "$clean_dir/context.txt" 'source-clean-before: yes'
assert_file_contains "$clean_dir/context.txt" 'source-clean-after: yes'
assert_file_contains "$clean_dir/context.txt" 'source-provenance: clean-source'
assert_file_contains "$clean_dir/context.txt" "cwd: $TMP_ROOT"
assert_file_contains "$clean_dir/context.txt" 'duration-seconds:'
assert_file_contains "$clean_dir/context.txt" 'redaction:'
assert_file_contains "$clean_dir/outputs.txt" "$TMP_ROOT/reports/unit results.trx"
assert_file_contains "$clean_dir/tools.txt" 'git:'
[ -s "$clean_dir/start.txt" ] || fail 'start.txt was not written'
[ -s "$clean_dir/finish.txt" ] || fail 'finish.txt was not written'
[ -s "$clean_dir/command.argv" ] || fail 'command.argv was not written'
expected_commit=$(git -C "$REPO" rev-parse HEAD)
expected_tree=$(git -C "$REPO" rev-parse 'HEAD^{tree}')
assert_file_contains "$clean_dir/source-before.txt" "commit: $expected_commit"
assert_file_contains "$clean_dir/source-before.txt" "tree: $expected_tree"
assert_file_contains "$clean_dir/source-after.txt" 'clean: yes'

# Redaction is intentionally limited to recognized option/assignment forms. These
# cases are within that documented coverage; URLs and positional secrets are out of
# scope and must not be passed to the helper.
status=0
output=$(
  "$HELPER" --artifacts "$ARTIFACTS" --check failing-check \
    --source-root "$REPO" -- \
    sh -c 'printf fail-stdout; printf fail-stderr >&2; exit 7' \
    --password=supersecret --api-key topsecret API_TOKEN=envsecret \
    PASSWORD=assignmentsecret 2>&1
) || status=$?
[ "$status" -eq 7 ] || fail "failing invocation did not preserve exit status 7 (got $status)"
assert_contains "$output" 'fail-stdout'
assert_contains "$output" 'fail-stderr'

failing_dir=$(single_check_dir "$ARTIFACTS" failing-check)
assert_file_contains "$failing_dir/exit-status.txt" '7'
assert_file_contains "$failing_dir/context.txt" 'exit-status: 7'
assert_file_contains "$failing_dir/command.argv" '[REDACTED]'
for secret in supersecret topsecret envsecret assignmentsecret; do
  assert_secret_absent "$failing_dir" "$secret"
done
assert_secret_absent "$ARTIFACTS" "$VERIFICATION_TEST_HIDDEN_SECRET"

# A second invocation with the same check name must allocate a separate directory.
"$HELPER" --artifacts "$ARTIFACTS" --check clean-check --source-root "$REPO" -- \
  sh -c 'exit 0' >/dev/null 2>&1
count=0
for candidate in "$ARTIFACTS"/clean-check.*; do
  [ -d "$candidate" ] && count=$((count + 1))
done
[ "$count" -eq 2 ] || fail "expected two unique clean-check directories, found $count"

# Dirty working trees must be recorded as dirty, never as clean-source provenance.
printf '%s\n' 'dirty' >> "$REPO/README.md"
status=0
dirty_output=$(
  "$HELPER" --artifacts "$ARTIFACTS" --check dirty-check --source-root "$REPO" -- true 2>&1
) || status=$?
[ "$status" -eq 0 ] || fail "dirty-tree invocation returned $status"
dirty_dir=$(single_check_dir "$ARTIFACTS" dirty-check)
assert_file_contains "$dirty_dir/context.txt" 'source-clean-before: no'
assert_file_contains "$dirty_dir/context.txt" 'source-provenance: dirty-source-tree'
assert_contains "$dirty_output" 'marked dirty-source-tree'
git -C "$REPO" checkout -- README.md

# A failed git status query must not be mistaken for a clean tree.
REAL_GIT=$(command -v git)
SHIM_DIR="$TMP_ROOT/git-status-failure"
mkdir -p "$SHIM_DIR"
cat > "$SHIM_DIR/git" <<EOF
#!/usr/bin/env sh
case "\$*" in
  *" status "*) printf '%s\n' 'simulated git status failure' >&2; exit 1 ;;
esac
exec "$REAL_GIT" "\$@"
EOF
chmod +x "$SHIM_DIR/git"

status=0
unavailable_output=$(
  PATH="$SHIM_DIR:$PATH" "$HELPER" --artifacts "$ARTIFACTS" --check unavailable-check \
    --source-root "$REPO" -- true 2>&1
) || status=$?
[ "$status" -eq 0 ] || fail "failed-status invocation returned $status"
unavailable_dir=$(single_check_dir "$ARTIFACTS" unavailable-check)
assert_file_contains "$unavailable_dir/source-before.txt" 'clean: unknown'
assert_file_contains "$unavailable_dir/source-before.txt" 'status-query: failed'
assert_file_contains "$unavailable_dir/source-after.txt" 'clean: unknown'
assert_file_contains "$unavailable_dir/context.txt" 'source-clean-before: unknown'
assert_file_contains "$unavailable_dir/context.txt" 'source-clean-after: unknown'
assert_file_contains "$unavailable_dir/context.txt" 'source-provenance: unavailable'
if grep -F 'source-provenance: clean-source' "$unavailable_dir/context.txt" >/dev/null 2>&1; then
  fail 'failed git status query was reported as clean-source provenance'
fi
assert_contains "$unavailable_output" 'source state unavailable'

# An explicitly supplied non-repository source root is rejected before any evidence
# directory is created; it can never be reported as clean or verified.
NON_REPO="$TMP_ROOT/not-a-repository"
mkdir -p "$NON_REPO"
status=0
nonrepo_output=$(
  "$HELPER" --artifacts "$TMP_ROOT/nonrepo-artifacts" --check nonrepo \
    --source-root "$NON_REPO" -- true 2>&1
) || status=$?
[ "$status" -eq 2 ] || fail "non-repository source root returned $status instead of 2"
assert_contains "$nonrepo_output" 'not inside a git repository'
[ ! -e "$TMP_ROOT/nonrepo-artifacts" ] || fail 'invalid source root created an artifact directory'

# Without an explicit source root, a non-git working directory is recorded as
# unavailable provenance rather than failing or claiming a clean source.
NON_GIT_CWD="$TMP_ROOT/no-git-cwd"
mkdir -p "$NON_GIT_CWD"
status=0
(
  cd "$NON_GIT_CWD"
  GIT_CEILING_DIRECTORIES="$TMP_ROOT" \
    "$HELPER" --artifacts "$TMP_ROOT/nogit-artifacts" --check no-git -- true
) >/dev/null 2>&1 || status=$?
[ "$status" -eq 0 ] || fail "non-git working directory returned $status"
nogit_dir=$(single_check_dir "$TMP_ROOT/nogit-artifacts" no-git)
assert_file_contains "$nogit_dir/source-before.txt" 'repository: unavailable'
assert_file_contains "$nogit_dir/source-before.txt" 'clean: unknown'
assert_file_contains "$nogit_dir/context.txt" 'source-provenance: unavailable'

# Nested wrappers and missing commands must fail without losing a meaningful status.
status=0
nested_output=$(
  DNSMASQ_WEBUI_VERIFICATION_CONTEXT_DIR=/already-recording \
    "$HELPER" --artifacts "$ARTIFACTS" --check nested-check -- true 2>&1
) || status=$?
[ "$status" -eq 2 ] || fail "nested invocation returned $status instead of 2"
assert_contains "$nested_output" 'nested verification wrapper refused'
if find "$ARTIFACTS" -mindepth 1 -maxdepth 1 -type d -name 'nested-check.*' | grep -q .; then
  fail 'nested invocation created an evidence directory'
fi

status=0
"$HELPER" --artifacts "$ARTIFACTS" --check missing-command -- \
  dnsmasq-webui-command-that-does-not-exist >/dev/null 2>&1 || status=$?
[ "$status" -eq 127 ] || fail "missing command returned $status instead of 127"
missing_dir=$(single_check_dir "$ARTIFACTS" missing-command)
assert_file_contains "$missing_dir/exit-status.txt" '127'

status=0
"$HELPER" --artifacts "$ARTIFACTS" --check no-command >/dev/null 2>&1 || status=$?
[ "$status" -eq 2 ] || fail "missing command argument returned $status instead of 2"

printf '%s\n' 'record-verification-context regression: PASS'
