#!/usr/bin/env sh
set -eu
SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
TEST_DIR=$(mktemp -d)
FIXTURE_MOUNT=$(mktemp -d /tmp/dnsmasq-webui-smoke.cleanup-XXXXXX)
trap 'rm -rf "$TEST_DIR" "$FIXTURE_MOUNT"' 0
trap 'exit 1' HUP INT TERM
TEST_SHELL_BIN=${TEST_SHELL_BIN:-${TEST_SHELL:-sh}}
TEST_SHELL_ARG=${TEST_SHELL_ARG:-}
run_test_shell() {
  if [ -n "$TEST_SHELL_ARG" ]; then "$TEST_SHELL_BIN" "$TEST_SHELL_ARG" "$@"; else "$TEST_SHELL_BIN" "$@"; fi
}
mkdir "$TEST_DIR/bin"
HARNESS_CALLS="$TEST_DIR/calls"
export HARNESS_CALLS FIXTURE_MOUNT
cat > "$TEST_DIR/bin/docker" <<'MOCK'
#!/bin/sh
printf '%s\n' "$*" >> "$HARNESS_CALLS"
case "$1" in
  compose) [ "${FAIL_STOP:-false}" != true ] ;;
  network) : ;;
  run) find "$FIXTURE_MOUNT" -mindepth 1 -depth -delete ;;
  *) exit 97 ;;
esac
MOCK
chmod +x "$TEST_DIR/bin/docker"
PATH="$TEST_DIR/bin:$PATH"
export PATH
project="dnsmasq-webui-smoke-$$"
printf '{"name":"%s"}\n' "$project" > "$FIXTURE_MOUNT/compose.smoke.json"
printf 'retained data\n' > "$FIXTURE_MOUNT/data"
if run_test_shell "$SCRIPT_DIR/cleanup-test-harness.sh" "$TEST_DIR" "$project" >/dev/null 2>&1; then
  echo 'unsafe cleanup target accepted' >&2; exit 1
fi
if run_test_shell "$SCRIPT_DIR/cleanup-test-harness.sh" "$FIXTURE_MOUNT" dnsmasq-webui-smoke-1 >/dev/null 2>&1; then
  echo 'mismatched project accepted' >&2; exit 1
fi
[ ! -e "$HARNESS_CALLS" ]
FAIL_STOP=true
export FAIL_STOP
if run_test_shell "$SCRIPT_DIR/cleanup-test-harness.sh" "$FIXTURE_MOUNT" "$project" >/dev/null 2>&1; then
  echo 'failed stop reported success' >&2; exit 1
fi
[ -f "$FIXTURE_MOUNT/data" ]
! grep -q '^run ' "$HARNESS_CALLS"
unset FAIL_STOP
run_test_shell "$SCRIPT_DIR/cleanup-test-harness.sh" "$FIXTURE_MOUNT" "$project"
[ ! -d "$FIXTURE_MOUNT" ]
grep -Fq "network rm $project-testnet" "$HARNESS_CALLS"
grep -Fq 'run --rm --network none --mount' "$HARNESS_CALLS"
! grep -q 'prune' "$HARNESS_CALLS"
cp "$HARNESS_CALLS" "$TEST_DIR/first-cleanup"
run_test_shell "$SCRIPT_DIR/cleanup-test-harness.sh" "$FIXTURE_MOUNT" "$project"
cmp "$HARNESS_CALLS" "$TEST_DIR/first-cleanup"
printf 'isolated harness cleanup checks passed\n'
