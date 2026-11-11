#!/usr/bin/env sh
set -eu
SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
TEST_DIR=$(mktemp -d)
trap 'rm -rf "$TEST_DIR"' 0
trap 'exit 1' HUP INT TERM
mkdir "$TEST_DIR/bin" "$TEST_DIR/source" "$TEST_DIR/mount"
printf 'fixture\n' > "$TEST_DIR/source/sample.conf"
printf 'sample lease\n' > "$TEST_DIR/source/leases"
printf 'real lease\n' > "$TEST_DIR/mount/leases"
printf 'managed\n' > "$TEST_DIR/mount/zz-dnsmasq-webui.conf"
for tool in docker curl wget; do
  cat > "$TEST_DIR/bin/$tool" <<'MOCK'
#!/bin/sh
printf 'unexpected external call: %s %s\n' "$0" "$*" >> "$HARNESS_CALLS"
exit 97
MOCK
  chmod +x "$TEST_DIR/bin/$tool"
done
HARNESS_CALLS="$TEST_DIR/calls"
export HARNESS_CALLS
PATH="$TEST_DIR/bin:$PATH"
export PATH
"$SCRIPT_DIR/prepare-test-mount.sh" --prepare-only --source "$TEST_DIR/source" --mount "$TEST_DIR/mount" --build
[ ! -e "$HARNESS_CALLS" ] || { cat "$HARNESS_CALLS" >&2; exit 1; }
[ "$(cat "$TEST_DIR/mount/leases")" = 'real lease' ]
[ "$(cat "$TEST_DIR/mount/zz-dnsmasq-webui.conf")" = managed ]
[ "$(cat "$TEST_DIR/mount/sample.conf")" = fixture ]
"$SCRIPT_DIR/prepare-test-mount.sh" --prepare-only --source "$TEST_DIR/source" --mount "$TEST_DIR/mount" --dnsmasq-version 2.91
[ ! -e "$HARNESS_CALLS" ] || { cat "$HARNESS_CALLS" >&2; exit 1; }
if "$SCRIPT_DIR/prepare-test-mount.sh" --prepare-only --source "$TEST_DIR/source" --mount / --clear >/dev/null 2>&1; then
  echo "expected root mount rejection" >&2
  exit 1
fi
if "$SCRIPT_DIR/prepare-test-mount.sh" --prepare-only --source "$TEST_DIR/source" --mount "$TEST_DIR/source/child" --clear >/dev/null 2>&1; then
  echo "expected source-descendant mount rejection" >&2
  exit 1
fi
printf 'prepare-only checks passed\n'
