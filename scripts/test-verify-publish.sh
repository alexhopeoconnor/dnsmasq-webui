#!/usr/bin/env sh
set -eu
SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
TEST_DIR=$(mktemp -d)
trap 'rm -rf "$TEST_DIR"' 0
trap 'exit 1' HUP INT TERM
TEST_SHELL_BIN=${TEST_SHELL_BIN:-${TEST_SHELL:-sh}}
TEST_SHELL_ARG=${TEST_SHELL_ARG:-}
run_test_shell() {
  if [ -n "$TEST_SHELL_ARG" ]; then "$TEST_SHELL_BIN" "$TEST_SHELL_ARG" "$@"; else "$TEST_SHELL_BIN" "$@"; fi
}
mkdir -p "$TEST_DIR/bin" "$TEST_DIR/publish/wwwroot"
PROBE_CALLS="$TEST_DIR/calls"
export PROBE_CALLS
cat > "$TEST_DIR/bin/docker" <<'MOCK'
#!/bin/sh
printf '%s\n' "$*" >> "$PROBE_CALLS"
case "$1" in
  info) printf '%s\n' "${PROBE_ARCH:-x86_64}" ;;
  run) printf '%s\n' "${PROBE_OUTPUT:-dnsmasq-webui 0.0.11+test}" ;;
  rm) : ;;
  *) exit 97 ;;
esac
MOCK
chmod +x "$TEST_DIR/bin/docker"
PATH="$TEST_DIR/bin:$PATH"
export PATH
for file in DnsmasqWebUI DnsmasqWebUI.dll libhostfxr.so libcoreclr.so System.Private.CoreLib.dll wwwroot/app.css; do
  printf 'fixture\n' > "$TEST_DIR/publish/$file"
done
printf 'dnsmasq-webui --version v1\n' > "$TEST_DIR/publish/installer-preflight"
runtime_version=$(sed -n 's/.*<RuntimeFrameworkVersion>\([^<]*\)<\/RuntimeFrameworkVersion>.*/\1/p' "$SCRIPT_DIR/../Directory.Build.props")
printf '{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"%s"},{"name":"Microsoft.AspNetCore.App","version":"%s"}]}}\n' "$runtime_version" "$runtime_version" > "$TEST_DIR/publish/DnsmasqWebUI.runtimeconfig.json"
# Test fixtures may be created under a restrictive harness umask; model the normalized
# generated payload expected by verify-publish.
find "$TEST_DIR/publish" -type d -exec chmod 755 {} +
find "$TEST_DIR/publish" -type f -exec chmod 644 {} +
chmod 755 "$TEST_DIR/publish/DnsmasqWebUI"
run_test_shell "$SCRIPT_DIR/verify-publish.sh" linux-x64 "$TEST_DIR/publish" v0.0.11
grep -Fq -- '--network none --read-only' "$PROBE_CALLS"
grep -Fq -- '--user 65534:65534' "$PROBE_CALLS"
chmod 600 "$TEST_DIR/publish/libhostfxr.so"
: > "$PROBE_CALLS"
if run_test_shell "$SCRIPT_DIR/verify-publish.sh" linux-x64 "$TEST_DIR/publish" v0.0.11 > "$TEST_DIR/permission.log" 2>&1; then
  echo 'owner-only runtime library accepted' >&2; exit 1
fi
grep -Fq 'non-root service account cannot read' "$TEST_DIR/permission.log"
! grep -q '^run ' "$PROBE_CALLS"
chmod 644 "$TEST_DIR/publish/libhostfxr.so"
ln "$TEST_DIR/publish/libcoreclr.so" "$TEST_DIR/publish/libcoreclr.link.so"
: > "$PROBE_CALLS"
if run_test_shell "$SCRIPT_DIR/verify-publish.sh" linux-x64 "$TEST_DIR/publish" v0.0.11 > "$TEST_DIR/hardlink.log" 2>&1; then
  echo 'hard-linked runtime library accepted' >&2; exit 1
fi
grep -Fq 'hard-linked files' "$TEST_DIR/hardlink.log"
! grep -q '^run ' "$PROBE_CALLS"
rm "$TEST_DIR/publish/libcoreclr.link.so"
ln -s libcoreclr.so "$TEST_DIR/publish/libcoreclr.link.so"
: > "$PROBE_CALLS"
if run_test_shell "$SCRIPT_DIR/verify-publish.sh" linux-x64 "$TEST_DIR/publish" v0.0.11 > "$TEST_DIR/symlink.log" 2>&1; then
  echo 'symlinked runtime library accepted' >&2; exit 1
fi
grep -Fq 'symbolic links' "$TEST_DIR/symlink.log"
! grep -q '^run ' "$PROBE_CALLS"
rm "$TEST_DIR/publish/libcoreclr.link.so"
PROBE_ARCH=aarch64
export PROBE_ARCH
: > "$PROBE_CALLS"
if run_test_shell "$SCRIPT_DIR/verify-publish.sh" linux-x64 "$TEST_DIR/publish" v0.0.11; then
  echo 'non-native runtime accepted' >&2; exit 1
fi
! grep -q '^run ' "$PROBE_CALLS"
unset PROBE_ARCH
cp "$TEST_DIR/publish/DnsmasqWebUI.runtimeconfig.json" "$TEST_DIR/runtimeconfig"
sed 's/"version":"[^"]*"/"version":"0.0.0"/g' "$TEST_DIR/runtimeconfig" > "$TEST_DIR/publish/DnsmasqWebUI.runtimeconfig.json"
: > "$PROBE_CALLS"
if run_test_shell "$SCRIPT_DIR/verify-publish.sh" linux-x64 "$TEST_DIR/publish" v0.0.11; then
  echo 'wrong packaged runtime accepted' >&2; exit 1
fi
! grep -q '^run ' "$PROBE_CALLS"
cp "$TEST_DIR/runtimeconfig" "$TEST_DIR/publish/DnsmasqWebUI.runtimeconfig.json"
PROBE_OUTPUT='dnsmasq-webui 0.0.10'
export PROBE_OUTPUT
if run_test_shell "$SCRIPT_DIR/verify-publish.sh" linux-x64 "$TEST_DIR/publish" v0.0.11; then
  echo 'wrong candidate version accepted' >&2; exit 1
fi
unset PROBE_OUTPUT
printf 'secret\n' > "$TEST_DIR/publish/appsettings.Overrides.json"
: > "$PROBE_CALLS"
if run_test_shell "$SCRIPT_DIR/verify-publish.sh" linux-x64 "$TEST_DIR/publish" v0.0.11; then
  echo 'local credentials accepted in payload' >&2; exit 1
fi
! grep -q '^run ' "$PROBE_CALLS"
printf 'release payload verification checks passed\n'
