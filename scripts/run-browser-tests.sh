#!/usr/bin/env sh
# Run browser acceptance tests against a fresh disposable dnsmasq harness.
#
# Unlike the ordinary compose workflow, this script always delegates fixture creation to the
# isolated smoke harness. It never reads or writes testdata-mount and only removes a validated
# /tmp/dnsmasq-webui-smoke.* directory that it created for this run.
set -eu

SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
REPO_ROOT=$(CDPATH= cd -- "$SCRIPT_DIR/.." && pwd)
# The verification helper records the source checkout from the current directory. Run
# from the repository root so evidence is attached to this checkout, and so a non-git
# source tree is recorded as unavailable rather than failing an explicit source root.
cd "$REPO_ROOT"
SMOKE_SCRIPT="$SCRIPT_DIR/smoke-test-harness.sh"
PROXY_COMPOSE="$REPO_ROOT/docker-compose.browser-proxy.yml"
BROWSER_PROJECT_FILE="$REPO_ROOT/src/DnsmasqWebUI.BrowserTests/DnsmasqWebUI.BrowserTests.csproj"
BROWSER_PROJECT_DIR="$REPO_ROOT/src/DnsmasqWebUI.BrowserTests"
BROWSER_DNS_QUERY="$SCRIPT_DIR/browser-dns-query.sh"
BROWSER_RETRY_FAULT="$SCRIPT_DIR/browser-arm-retry-fault.sh"
BROWSER_APPLY_FAILURE="$SCRIPT_DIR/browser-arm-apply-failure.sh"
BROWSER_MANUAL_RESTORE="$SCRIPT_DIR/browser-manual-restore-fixture.sh"
BROWSER_HOLD_APPLY="$SCRIPT_DIR/browser-hold-apply.sh"
BROWSER_LEASE_POLL="$SCRIPT_DIR/browser-lease-poll-fixture.sh"
VERIFICATION_HELPER="$SCRIPT_DIR/record-verification-context.sh"
ARTIFACT_ROOT=${DNSMASQ_WEBUI_BROWSER_ARTIFACTS:-"$REPO_ROOT/artifacts/browser"}
# Browser tests run from their build output directory. Normalize a caller-provided relative
# artifact path before forwarding it so traces stay with the harness evidence rather than
# being hidden beneath bin/.
case "$ARTIFACT_ROOT" in
  /*) ;;
  *) ARTIFACT_ROOT="$REPO_ROOT/$ARTIFACT_ROOT" ;;
esac
DNSMASQ_VERSION=${DNSMASQ_WEBUI_BROWSER_DNSMASQ_VERSION:-2.93}
DNSMASQ_FEATURES=${DNSMASQ_WEBUI_BROWSER_DNSMASQ_FEATURES:-default}
APP_UMASK=${DNSMASQ_WEBUI_BROWSER_APP_UMASK:-0077}
TEST_FILTER=${DNSMASQ_WEBUI_BROWSER_TEST_FILTER:-}
KEEP=false
INSTALL_BROWSER=true
BROWSER_PROJECT=""
BROWSER_MOUNT=""
BROWSER_COMPOSE=""
BROWSER_NETWORK=""
PROXY_PROJECT=""
COMPOSE_COMMAND=""
DNS_ADDRESS=""
STATUS_FAULT_MARKER="/data/.dnsmasq-webui-browser-status-fault"
APP_PATH_BASE=""
APPLY_FAILURE_COMMAND=""
HOLD_APPLY_COMMAND=""
LEASE_POLL_COMMAND=""
RETRY_FAULT_COMMAND=""
PROXY_URL=""

usage() {
  cat <<'EOF'
Usage: scripts/run-browser-tests.sh [OPTIONS]

Create an isolated Docker dnsmasq fixture, run direct and authenticated /dns proxy browser
workflows, collect diagnostics, then remove the temporary fixture.

Options:
  --keep                     Retain the isolated containers and /tmp mount after the run.
  --skip-browser-install     Do not run the generated Playwright Chromium installer.
  --dnsmasq-version VERSION  Fixed daemon version (default: 2.93).
  --dnsmasq-features PROFILE default or dnssec-nftset (default: default).
  --app-umask MODE           Application umask passed to the isolated harness (default: 0077).
  -h, --help                 Show this help.

The script refuses TESTDATA_MOUNT because browser tests must never use the ordinary mount.
EOF
}

fail() {
  printf '%s\n' "Browser acceptance tests: $*" >&2
  exit 1
}

require_command() {
  command -v "$1" >/dev/null 2>&1 || fail "required command is not available: $1"
}

shell_quote() {
  # The generated commands are passed to /bin/sh by the .NET fixture. Quote every dynamic
  # value because project names, compose paths and test names are not shell syntax.
  printf "'%s'" "$(printf '%s' "$1" | sed "s/'/'\"'\"'/g")"
}

safe_mount() {
  case "$1" in
    /tmp/dnsmasq-webui-smoke.*) return 0 ;;
    *) fail "refusing a non-disposable harness mount: $1" ;;
  esac
}

capture_harness_artifacts() {
  [ -n "$BROWSER_PROJECT" ] || return 0
  [ -f "$BROWSER_COMPOSE" ] || return 0
  mkdir -p "$ARTIFACT_ROOT"
  docker compose -p "$BROWSER_PROJECT" -f "$BROWSER_COMPOSE" logs --no-color > "$ARTIFACT_ROOT/harness.log" 2>&1 || true
  docker compose -p "$BROWSER_PROJECT" -f "$BROWSER_COMPOSE" ps > "$ARTIFACT_ROOT/harness-ps.txt" 2>&1 || true
  docker compose -p "$BROWSER_PROJECT" -f "$BROWSER_COMPOSE" exec -T app sh -c \
    'stat -c "%n mode=%a uid=%u gid=%g" /data/zz-dnsmasq-webui.conf /data/zz-dnsmasq-webui.hosts 2>&1 || true' \
    > "$ARTIFACT_ROOT/harness-file-metadata.txt" 2>&1 || true
  if [ -n "$PROXY_PROJECT" ]; then
    DNSMASQ_WEBUI_BROWSER_NETWORK="$BROWSER_NETWORK" \
      docker compose -p "$PROXY_PROJECT" -f "$PROXY_COMPOSE" logs --no-color > "$ARTIFACT_ROOT/proxy.log" 2>&1 || true
  fi
}

cleanup() {
  cleanup_status=$?
  capture_harness_artifacts

  if [ "$KEEP" = true ]; then
    if [ -n "$BROWSER_PROJECT" ]; then
      printf '%s\n' "Retained browser fixture: project=$BROWSER_PROJECT mount=$BROWSER_MOUNT compose=$BROWSER_COMPOSE"
    fi
    return
  fi

  if [ -n "$PROXY_PROJECT" ]; then
    DNSMASQ_WEBUI_BROWSER_NETWORK="$BROWSER_NETWORK" \
      docker compose -p "$PROXY_PROJECT" -f "$PROXY_COMPOSE" down --remove-orphans --rmi local >/dev/null 2>&1 || cleanup_status=1
  fi
  if [ -n "$BROWSER_MOUNT" ] && [ -n "$BROWSER_PROJECT" ]; then
    "$SCRIPT_DIR/cleanup-test-harness.sh" "$BROWSER_MOUNT" "$BROWSER_PROJECT" > "$ARTIFACT_ROOT/cleanup.log" 2>&1 || {
      printf '%s\n' "Browser acceptance tests: cleanup failed; see $ARTIFACT_ROOT/cleanup.log" >&2
      cleanup_status=1
    }
  fi
  trap - EXIT INT TERM
  exit "$cleanup_status"
}

wait_for_proxy() {
  proxy_url=$1
  elapsed=0
  while [ "$elapsed" -lt 60 ]; do
    if curl --fail --silent --show-error --user browser:browser-password "$proxy_url/healthz/ready" | grep -F '"status":"ok"' >/dev/null 2>&1; then
      return 0
    fi
    sleep 1
    elapsed=$((elapsed + 1))
  done
  return 1
}

extract_harness_details() {
  smoke_log=$1
  details=$(awk '/^Keeping harness project / { project=$4; mount=$7 } END { if (project != "" && mount != "") print project "|" mount }' "$smoke_log")
  [ -n "$details" ] || fail "the isolated smoke harness did not report its retained project and mount"
  BROWSER_PROJECT=${details%%|*}
  BROWSER_MOUNT=${details#*|}
  safe_mount "$BROWSER_MOUNT"
  BROWSER_COMPOSE="$BROWSER_MOUNT/compose.smoke.json"
  [ -f "$BROWSER_COMPOSE" ] || fail "retained harness is missing $BROWSER_COMPOSE"
  BROWSER_NETWORK="$BROWSER_PROJECT-testnet"
}

prepare_browser() {
  dotnet restore "$BROWSER_PROJECT_FILE" --locked-mode
  dotnet build "$BROWSER_PROJECT_FILE" -c Release --no-restore

  if [ "$INSTALL_BROWSER" != true ]; then
    return
  fi

  output_dir="$BROWSER_PROJECT_DIR/bin/Release/net10.0"
  playwright_dll="$output_dir/Microsoft.Playwright.dll"
  runtime_config="$output_dir/DnsmasqWebUI.BrowserTests.runtimeconfig.json"
  deps_file="$output_dir/DnsmasqWebUI.BrowserTests.deps.json"
  [ -f "$playwright_dll" ] || fail "Playwright assembly was not generated at $playwright_dll"
  [ -f "$runtime_config" ] || fail "Browser test runtime configuration is missing: $runtime_config"
  [ -f "$deps_file" ] || fail "Browser test dependency manifest is missing: $deps_file"
  # Recent Microsoft.Playwright packages generate playwright.ps1 only. Running the assembly
  # through dotnet exec works on Linux CI and avoids making PowerShell a release prerequisite.
  # GitHub runners can install OS dependencies non-interactively; a developer machine without
  # passwordless sudo still receives the user-scoped Chromium download and a clear launch error
  # if its existing libraries are insufficient.
  if [ "$(id -u)" -eq 0 ] || sudo -n true >/dev/null 2>&1; then
    dotnet exec --runtimeconfig "$runtime_config" --depsfile "$deps_file" "$playwright_dll" install --with-deps chromium
  else
    printf '%s\n' "Passwordless sudo is unavailable; installing Chromium without system dependencies."
    dotnet exec --runtimeconfig "$runtime_config" --depsfile "$deps_file" "$playwright_dll" install chromium
  fi
}

configure_controls() {
  app_id=$(docker compose -p "$BROWSER_PROJECT" -f "$BROWSER_COMPOSE" ps -q app)
  [ -n "$app_id" ] || fail "could not resolve the isolated app container"
  DNS_ADDRESS=$(docker inspect --format '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' "$app_id")
  [ -n "$DNS_ADDRESS" ] || fail "could not resolve the isolated dnsmasq container address"

  COMPOSE_COMMAND="docker compose -p $(shell_quote "$BROWSER_PROJECT") -f $(shell_quote "$BROWSER_COMPOSE")"
  DNS_VERIFY_COMMAND="$(shell_quote "$BROWSER_DNS_QUERY") --project $(shell_quote "$BROWSER_PROJECT") --compose $(shell_quote "$BROWSER_COMPOSE") --server $(shell_quote "$DNS_ADDRESS") --expect {name} {address}"
  DNS_ABSENT_COMMAND="$(shell_quote "$BROWSER_DNS_QUERY") --project $(shell_quote "$BROWSER_PROJECT") --compose $(shell_quote "$BROWSER_COMPOSE") --server $(shell_quote "$DNS_ADDRESS") --absent {name}"
  CONFIG_APPLY_COMMAND="$COMPOSE_COMMAND exec -T app sh -c 'pgrep -x dnsmasq >/dev/null && dnsmasq --test --conf-file=/data/dnsmasq-test.conf >/dev/null'"
  EXTERNAL_EDIT_COMMAND="$COMPOSE_COMMAND exec -T app sh -c 'printf \"%s\\n\" \"192.0.2.250 browser-external-conflict.test\" >> /data/zz-dnsmasq-webui.hosts'"
  LOG_COMMAND="$COMPOSE_COMMAND logs --no-color"
  APPLY_FAILURE_COMMAND="$(shell_quote "$BROWSER_APPLY_FAILURE") --project $(shell_quote "$BROWSER_PROJECT") --compose $(shell_quote "$BROWSER_COMPOSE")"
  HOLD_APPLY_COMMAND="$(shell_quote "$BROWSER_HOLD_APPLY") $(shell_quote "$BROWSER_PROJECT") $(shell_quote "$BROWSER_COMPOSE") {action}"
  LEASE_POLL_COMMAND="$(shell_quote "$BROWSER_LEASE_POLL") $(shell_quote "$BROWSER_PROJECT") $(shell_quote "$BROWSER_COMPOSE") {action} {name} {address}"
  MANUAL_RESTORE_COMMAND="$(shell_quote "$BROWSER_MANUAL_RESTORE") $(shell_quote "$BROWSER_PROJECT") $(shell_quote "$BROWSER_COMPOSE") {action} {name} {address}"
}

run_suite() {
  mode=$1
  target_url=$2
  expected_path_base=$3
  http_username=$4
  http_password=$5
  fault_command=$6
  mode_artifacts="$ARTIFACT_ROOT/$mode"
  mkdir -p "$mode_artifacts"

  suite_filter=""
  case "$mode" in
    direct|proxy-root)
      # These two scenarios require the prefixed proxy/fault fixture. The authenticated
      # root pass deliberately runs every other workflow, including all repair regressions.
      suite_filter='FullyQualifiedName!~Loading_failure_exposes_retry_and_recovery&FullyQualifiedName!~Proxy_path_base_preserves_assets_and_navigation'
      ;;
  esac
  if [ -n "$TEST_FILTER" ]; then
    if [ -n "$suite_filter" ]; then
      suite_filter="($suite_filter)&($TEST_FILTER)"
    else
      suite_filter="$TEST_FILTER"
    fi
  fi
  set -- "$BROWSER_PROJECT_FILE" -c Release --no-build --no-restore \
    --logger "trx;LogFileName=browser-$mode.trx" --results-directory "$mode_artifacts"
  if [ -n "$suite_filter" ]; then set -- "$@" --filter "$suite_filter"; fi

  DNSMASQ_WEBUI_BROWSER_ENABLED=true \
  DNSMASQ_WEBUI_BROWSER_ISOLATED_TARGET=true \
  DNSMASQ_WEBUI_BROWSER_URL="$target_url" \
  DNSMASQ_WEBUI_BROWSER_ARTIFACTS="$mode_artifacts/browser" \
  DNSMASQ_WEBUI_BROWSER_DNS_COMMAND="$DNS_VERIFY_COMMAND" \
  DNSMASQ_WEBUI_BROWSER_DNS_ABSENT_COMMAND="$DNS_ABSENT_COMMAND" \
  DNSMASQ_WEBUI_BROWSER_CONFIG_APPLY_COMMAND="$CONFIG_APPLY_COMMAND" \
  DNSMASQ_WEBUI_BROWSER_EXTERNAL_EDIT_COMMAND="$EXTERNAL_EDIT_COMMAND" \
  DNSMASQ_WEBUI_BROWSER_APPLY_FAILURE_COMMAND="$APPLY_FAILURE_COMMAND" \
  DNSMASQ_WEBUI_BROWSER_HOLD_APPLY_COMMAND="$HOLD_APPLY_COMMAND" \
  DNSMASQ_WEBUI_BROWSER_LEASE_POLL_COMMAND="$LEASE_POLL_COMMAND" \
  DNSMASQ_WEBUI_BROWSER_MANUAL_RESTORE_COMMAND="$MANUAL_RESTORE_COMMAND" \
  DNSMASQ_WEBUI_BROWSER_LOG_COMMAND="$LOG_COMMAND" \
  DNSMASQ_WEBUI_BROWSER_FAULT_COMMAND="$fault_command" \
  DNSMASQ_WEBUI_BROWSER_EXPECTED_PATH_BASE="$expected_path_base" \
  DNSMASQ_WEBUI_BROWSER_HTTP_USERNAME="$http_username" \
  DNSMASQ_WEBUI_BROWSER_HTTP_PASSWORD="$http_password" \
  "$VERIFICATION_HELPER" \
    --artifacts "$mode_artifacts/verification" \
    --check "browser-$mode" \
    --label "browser acceptance $mode" \
    --output "$mode_artifacts/browser-$mode.trx" \
    --output "$mode_artifacts/browser" \
    -- dotnet test "$@"
}

start_proxy() {
  PROXY_PROJECT="$BROWSER_PROJECT-browser-proxy"
  DNSMASQ_WEBUI_BROWSER_NETWORK="$BROWSER_NETWORK" \
    docker compose -p "$PROXY_PROJECT" -f "$PROXY_COMPOSE" up -d --build > "$ARTIFACT_ROOT/proxy-up.log" 2>&1 || \
    fail "could not start the authenticated proxy fixture (see $ARTIFACT_ROOT/proxy-up.log)"
  proxy_port=$(DNSMASQ_WEBUI_BROWSER_NETWORK="$BROWSER_NETWORK" \
    docker compose -p "$PROXY_PROJECT" -f "$PROXY_COMPOSE" port browser-proxy 8080)
  [ -n "$proxy_port" ] || fail "could not discover the proxy fixture port"
  PROXY_ROOT_URL="http://$proxy_port"
  PROXY_URL="$PROXY_ROOT_URL/dns"
  wait_for_proxy "$PROXY_ROOT_URL" || fail "authenticated proxy did not become ready at $PROXY_ROOT_URL"
  for protected_url in "$PROXY_ROOT_URL/healthz/ready" "$PROXY_URL/healthz/ready"; do
    status=$(curl --silent --output /dev/null --write-out '%{http_code}' "$protected_url")
    [ "$status" = 401 ] || fail "proxy did not require authentication at $protected_url (HTTP $status)"
  done
}

enable_path_base() {
  # Recreate only the disposable app after root-route acceptance. Its static network address
  # and all saved fixture state remain intact for the authenticated /dns pass.
  jq '.services.app.environment.Application__PathBase = "/dns"' "$BROWSER_COMPOSE" > "$BROWSER_COMPOSE.next"
  mv "$BROWSER_COMPOSE.next" "$BROWSER_COMPOSE"
  docker compose -p "$BROWSER_PROJECT" -f "$BROWSER_COMPOSE" up -d --no-deps app
  wait_for_proxy "$PROXY_URL" || fail "prefixed app did not become ready at $PROXY_URL"
}

while [ $# -gt 0 ]; do
  case "$1" in
    --keep)
      KEEP=true
      shift
      ;;
    --skip-browser-install)
      INSTALL_BROWSER=false
      shift
      ;;
    --dnsmasq-version)
      shift
      [ $# -gt 0 ] || fail "--dnsmasq-version requires a value"
      DNSMASQ_VERSION=$1
      shift
      ;;
    --dnsmasq-features)
      shift
      [ $# -gt 0 ] || fail "--dnsmasq-features requires a value"
      DNSMASQ_FEATURES=$1
      shift
      ;;
    --app-umask)
      shift
      [ $# -gt 0 ] || fail "--app-umask requires a value"
      APP_UMASK=$1
      shift
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      fail "unknown option: $1"
      ;;
  esac
done

[ -z "${TESTDATA_MOUNT:-}" ] || fail "TESTDATA_MOUNT is forbidden; browser tests create their own temporary mount"
require_command docker
require_command curl
require_command dotnet
require_command jq
require_command awk
require_command sed
[ -x "$SMOKE_SCRIPT" ] || fail "missing isolated smoke harness: $SMOKE_SCRIPT"
[ -x "$BROWSER_DNS_QUERY" ] || fail "missing isolated DNS probe: $BROWSER_DNS_QUERY"
[ -x "$BROWSER_RETRY_FAULT" ] || fail "missing isolated Retry fault control: $BROWSER_RETRY_FAULT"
[ -x "$BROWSER_APPLY_FAILURE" ] || fail "missing isolated apply-failure control: $BROWSER_APPLY_FAILURE"
[ -x "$BROWSER_HOLD_APPLY" ] || fail "missing isolated hold-apply control: $BROWSER_HOLD_APPLY"
[ -x "$BROWSER_LEASE_POLL" ] || fail "missing isolated lease-poll control: $BROWSER_LEASE_POLL"
[ -x "$VERIFICATION_HELPER" ] || fail "missing verification evidence helper: $VERIFICATION_HELPER"
[ -f "$PROXY_COMPOSE" ] || fail "missing proxy fixture: $PROXY_COMPOSE"

mkdir -p "$ARTIFACT_ROOT"
trap cleanup EXIT INT TERM
if command -v git >/dev/null 2>&1 && git -C "$REPO_ROOT" rev-parse --is-inside-work-tree >/dev/null 2>&1; then
  git -C "$REPO_ROOT" rev-parse HEAD > "$ARTIFACT_ROOT/source-revision.txt"
  git -C "$REPO_ROOT" status --short > "$ARTIFACT_ROOT/source-working-tree.txt"
fi

SMOKE_LOG="$ARTIFACT_ROOT/harness-smoke.log"
smoke_exit=0
DNSMASQ_WEBUI_TEST_PATH_BASE="$APP_PATH_BASE" \
  DNSMASQ_WEBUI_TEST_ENVIRONMENT=Testing \
  DNSMASQ_WEBUI_BROWSER_STATUS_FAULT_MARKER="$STATUS_FAULT_MARKER" \
  "$SMOKE_SCRIPT" --keep --dnsmasq-version "$DNSMASQ_VERSION" --dnsmasq-features "$DNSMASQ_FEATURES" \
  --app-umask "$APP_UMASK" --fresh-managed-hosts > "$SMOKE_LOG" 2>&1 || smoke_exit=$?
cat "$SMOKE_LOG"
extract_harness_details "$SMOKE_LOG"
[ "$smoke_exit" -eq 0 ] || fail "isolated smoke harness failed (see $SMOKE_LOG)"

APP_PORT=$(docker compose -p "$BROWSER_PROJECT" -f "$BROWSER_COMPOSE" port app 8080)
[ -n "$APP_PORT" ] || fail "could not discover the isolated application port"
# First exercise the actual root route, then reconfigure this disposable app for /dns.
APP_URL="http://$APP_PORT$APP_PATH_BASE"

prepare_browser
configure_controls

result=0
run_suite direct "$APP_URL" "" "" "" "" || result=1
start_proxy
run_suite proxy-root "$PROXY_ROOT_URL" "" "browser" "browser-password" "" || result=1
enable_path_base
RETRY_FAULT_COMMAND="$(shell_quote "$BROWSER_RETRY_FAULT") --app-project $(shell_quote "$BROWSER_PROJECT") --app-compose $(shell_quote "$BROWSER_COMPOSE") --proxy-project $(shell_quote "$PROXY_PROJECT") --proxy-compose $(shell_quote "$PROXY_COMPOSE") --marker $(shell_quote "$STATUS_FAULT_MARKER")"
run_suite proxy "$PROXY_URL" "/dns" "browser" "browser-password" "$RETRY_FAULT_COMMAND" || result=1

exit "$result"
