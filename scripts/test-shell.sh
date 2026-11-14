#!/usr/bin/env sh
# Run the delivery regressions in the requested POSIX-style shell.
set -eu
SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
TEST_SHELL_BIN=${TEST_SHELL_BIN:-${TEST_SHELL:-sh}}
TEST_SHELL_ARG=${TEST_SHELL_ARG:-}
export TEST_SHELL_BIN TEST_SHELL_ARG

run_test_shell() {
  if [ -n "$TEST_SHELL_ARG" ]; then
    "$TEST_SHELL_BIN" "$TEST_SHELL_ARG" "$@"
  else
    "$TEST_SHELL_BIN" "$@"
  fi
}

for script in install.sh publish-self-contained.sh prepare-test-mount.sh smoke-test-harness.sh cleanup-test-harness.sh verify-publish.sh entrypoint.sh \
  run-browser-tests.sh record-verification-context.sh browser-dns-query.sh browser-arm-retry-fault.sh browser-arm-apply-failure.sh browser-hold-apply.sh browser-lease-poll-fixture.sh browser-manual-restore-fixture.sh; do
  run_test_shell -n "$SCRIPT_DIR/$script"
done
for test in test-install-defaults.sh test-install-config.sh test-install-upgrade.sh test-prepare-test-mount.sh test-cleanup-test-harness.sh test-publish-permissions.sh test-verify-publish.sh test-verification-context.sh; do
  run_test_shell "$SCRIPT_DIR/$test"
done
