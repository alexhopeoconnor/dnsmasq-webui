#!/usr/bin/env sh
# Exercise real installer helpers using only temporary files. Never source env data.
set -eu
SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
TEST_DIR=$(mktemp -d)
cleanup() {
  rm -rf "$TEST_DIR"
  rm -f "${CONFIG_SET_FILE:-}" "${CONFIG_VARS_FILE:-}"
}
trap cleanup 0
trap 'exit 1' HUP INT TERM
sed '/^# Parse args$/,$d' "$SCRIPT_DIR/install.sh" > "$TEST_DIR/helpers.sh"
. "$TEST_DIR/helpers.sh"
trap cleanup 0
CONFIG_VARS_FILE="$TEST_DIR/new-settings"
env_file="$TEST_DIR/service.env"
fail() { printf 'FAIL: %s\n' "$*" >&2; exit 1; }
assert_line() { grep -Fqx "$1" "$2" || fail "missing literal line: $1"; }

cat > "$env_file" <<'DATA'
# Preserve custom daemon and multiline systemd command quoting.
Dnsmasq__MainConfigPath="/etc/site/dnsmasq.conf"
Dnsmasq__RestartCommand="systemctl restart site-dnsmasq"
ASPNETCORE_URLS="http://127.0.0.1:9191"
Example="first
second with $literal and `literal`"
DATA
chmod 640 "$env_file"
cp "$env_file" "$TEST_DIR/original"
printf '%s\n' 'Application__ApplicationTitle=Home DNS' > "$CONFIG_VARS_FILE"
write_env_file "$env_file" "$DEFAULT_ASPNETCORE_URLS"
assert_line 'Dnsmasq__MainConfigPath="/etc/site/dnsmasq.conf"' "$env_file"
assert_line 'Dnsmasq__RestartCommand="systemctl restart site-dnsmasq"' "$env_file"
assert_line 'Application__ApplicationTitle="Home DNS"' "$env_file"
assert_line 'second with $literal and `literal`"' "$env_file"
[ "$(stat -c %a "$env_file")" = 640 ] || fail "existing env mode changed"
# Exact original block is preserved, including multiline text and its quotes.
tail -n +2 "$env_file" | head -c "$(wc -c < "$TEST_DIR/original")" > "$TEST_DIR/preserved"
cmp "$TEST_DIR/original" "$TEST_DIR/preserved" || fail "existing records changed"

cp "$env_file" "$TEST_DIR/before-noop"
: > "$CONFIG_VARS_FILE"
write_env_file "$env_file" "$DEFAULT_ASPNETCORE_URLS"
cmp "$env_file" "$TEST_DIR/before-noop" || fail "no-op update changed configuration"

cat > "$CONFIG_VARS_FILE" <<'DATA'
Literal=a=b "quotes" \path $HOME `touch should-not-exist` $(touch should-not-exist)
ASPNETCORE_URLS=
DATA
write_env_file "$env_file" "$DEFAULT_ASPNETCORE_URLS"
assert_line 'Literal="a=b \"quotes\" \\path $HOME `touch should-not-exist` $(touch should-not-exist)"' "$env_file"
[ "$(tail -n 1 "$env_file")" = 'ASPNETCORE_URLS=""' ] || fail "explicit empty value lost"
[ ! -e should-not-exist ] || fail "environment value executed"

cp "$env_file" "$TEST_DIR/before-invalid"
printf '%s\n' 'invalid-key=value' > "$CONFIG_VARS_FILE"
if write_env_file "$env_file" "$DEFAULT_ASPNETCORE_URLS"; then fail "invalid key accepted"; fi
cmp "$env_file" "$TEST_DIR/before-invalid" || fail "invalid input changed target"
if validate_assignment 'NoEquals'; then fail "missing equals accepted"; fi
if validate_assignment 'Good=first
second'; then fail "newline accepted"; fi

# A purge path is validated before uninstall touches services or files. These
# checks deliberately exercise the real entry point as well as the shared
# staging validator.
if "$SCRIPT_DIR/install.sh" --uninstall --purge --dir / >/dev/null 2>&1; then
  fail "root purge target accepted"
fi
mkdir -p "$TEST_DIR/purge-target"
ln -s "$TEST_DIR/purge-target" "$TEST_DIR/purge-link"
INSTALL_DIR="$TEST_DIR/purge-link"
if validate_install_target existing; then fail "symlinked install target accepted"; fi
INSTALL_DIR="$TEST_DIR/.."
if validate_install_target existing; then fail "dot-segment install target accepted"; fi
mkdir -p "$TEST_DIR/foreign"
printf 'do not move or delete me\n' > "$TEST_DIR/foreign/sentinel"
INSTALL_DIR="$TEST_DIR/foreign"
if validate_install_target existing; then fail "foreign non-empty install target accepted"; fi
[ -f "$TEST_DIR/foreign/sentinel" ] || fail "foreign target changed during validation"
INSTALL_DIR="/home/another-user"
if validate_install_target existing; then fail "another user's home accepted"; fi
if "$SCRIPT_DIR/install.sh" --uninstall --purge --dir "$TEST_DIR/foreign" >/dev/null 2>&1; then
  fail "foreign purge target accepted"
fi
[ -f "$TEST_DIR/foreign/sentinel" ] || fail "foreign target changed during purge rejection"
if "$SCRIPT_DIR/install.sh" --uninstall --purge --system --dir "$TEST_DIR/purge-target" >/dev/null 2>&1; then
  fail "--system with --dir accepted"
fi
if "$SCRIPT_DIR/publish-self-contained.sh" --no-clean linux-x64 '0.0.11 bad' >/dev/null 2>&1; then
  fail "unsafe publish version accepted"
fi

# Environment values must be literal, including trailing newlines rejected above.
export DNSMASQ_WEBUI_TestKey='from environment = "quoted"'
printf '%s\n' 'TestKey=from --set' > "$CONFIG_SET_FILE"
collect_config
[ "$(tail -n 1 "$CONFIG_VARS_FILE")" = 'TestKey=from --set' ] || fail "--set precedence changed"
assert_line 'TestKey=from environment = "quoted"' "$CONFIG_VARS_FILE"
unset DNSMASQ_WEBUI_TestKey
printf 'install configuration checks passed\n'
