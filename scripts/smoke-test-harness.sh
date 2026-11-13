#!/usr/bin/env sh
# Run an isolated end-to-end smoke test against the Docker dnsmasq harness.
#
# This deliberately never touches testdata-mount or the default compose project. It creates a
# temporary bind mount, seeds a managed overlay before dnsmasq starts, and proves the overlay is
# live after the app starts (as well as checking the API's include order and Hosts source inventory).
set -eu

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
COMPOSE_FILE="$REPO_ROOT/docker-compose.test.yml"
SOURCE_DIR="$REPO_ROOT/testdata"
URL=""
DNSMASQ_VERSION="${DNSMASQ_VERSION:-latest}"
DNSMASQ_FEATURES="${DNSMASQ_FEATURES:-default}"
APP_UMASK="${DNSMASQ_WEBUI_TEST_UMASK:-0077}"
# Browser proxy fixture can set this before the isolated Compose config is rendered. Keeping it
# explicit here prevents a caller's normal environment from accidentally leaking a path base
# into unrelated harness runs.
TEST_PATH_BASE="${DNSMASQ_WEBUI_TEST_PATH_BASE:-}"
TEST_ENVIRONMENT="${DNSMASQ_WEBUI_TEST_ENVIRONMENT:-Production}"
BROWSER_STATUS_FAULT_MARKER="${DNSMASQ_WEBUI_BROWSER_STATUS_FAULT_MARKER:-}"
FRESH_MANAGED_HOSTS=false
KEEP=false
TIMEOUT_SECONDS=120
PROJECT_NAME="dnsmasq-webui-smoke-$$"
NETWORK_NAME="$PROJECT_NAME-testnet"
NETWORK_CREATED=false
DNS_ADDRESS=""
MOUNT_DIR=""
STARTED=false

usage() {
  echo "Usage: $0 [OPTIONS]"
  echo ""
  echo "Run the Docker harness in an isolated temporary mount and verify the managed overlay end to end."
  echo ""
  echo "Options:"
  echo "  --dnsmasq-version VERSION  Pass DNSMASQ_VERSION to the Docker build (default: latest)."
  echo "  --dnsmasq-features PROFILE default or dnssec-nftset for an upstream source build."
  echo "  --app-umask MODE          Run the container application with a test-only umask (default: 0077)."
  echo "  --fresh-managed-hosts     Do not seed Hosts; prove startup creates a readable managed file."
  echo "  --timeout SECONDS          Readiness/DNS wait timeout (default: 120)."
  echo "  --keep                     Keep the temporary containers and mount for inspection on completion/failure."
  echo "  -h, --help                 Show this help."
}

fail() {
  echo "Smoke test failed: $*" >&2
  if [ "$STARTED" = true ]; then
    echo "--- app logs ---" >&2
    docker compose -p "$PROJECT_NAME" -f "$COMPOSE_FILE" logs --no-color app >&2 || true
  fi
  exit 1
}

cleanup() {
  cleanup_result=$?
  trap - EXIT INT TERM
  if [ "$KEEP" = true ]; then
    if [ -n "$MOUNT_DIR" ]; then
      echo "Keeping harness project $PROJECT_NAME and mount $MOUNT_DIR"
      [ -z "$URL" ] || printf 'Interactive UI: %s\n' "$URL"
      printf 'Cleanup: %s/cleanup-test-harness.sh %s %s\n' "$SCRIPT_DIR" "$MOUNT_DIR" "$PROJECT_NAME"
    fi
    exit "$cleanup_result"
  fi
  case "$MOUNT_DIR" in
    /tmp/dnsmasq-webui-smoke.*)
      if ! "$SCRIPT_DIR/cleanup-test-harness.sh" "$MOUNT_DIR" "$PROJECT_NAME"; then
        echo "Error: harness cleanup is incomplete; retained mount: $MOUNT_DIR" >&2
        cleanup_result=1
      fi
      ;;
  esac
  exit "$cleanup_result"
}

require_command() {
  command -v "$1" >/dev/null 2>&1 || fail "required command is not available: $1"
}

get_json() {
  curl --fail --silent --show-error "$URL$1"
}

wait_for_ready() {
  elapsed=0
  while [ "$elapsed" -lt "$TIMEOUT_SECONDS" ]; do
    if get_json "/healthz/ready" | jq -e '.status == "ok"' >/dev/null 2>&1; then
      return
    fi
    sleep 2
    elapsed=$((elapsed + 2))
  done
  fail "app did not become ready within ${TIMEOUT_SECONDS}s"
}

wait_for_dns_answer() {
  name="$1"
  address="$2"
  elapsed=0
  output=""
  while [ "$elapsed" -lt "$TIMEOUT_SECONDS" ]; do
    output="$(docker compose -p "$PROJECT_NAME" -f "$COMPOSE_FILE" exec -T dhcp-client-dns-a nslookup "$name" "$DNS_ADDRESS" 2>&1 || true)"
    if printf '%s\n' "$output" | grep -F "$address" >/dev/null 2>&1; then
      return
    fi
    sleep 2
    elapsed=$((elapsed + 2))
  done
  echo "$output" >&2
  fail "dnsmasq did not answer $name with $address"
}

while [ $# -gt 0 ]; do
  case "$1" in
    --dnsmasq-version)
      shift
      [ $# -gt 0 ] || fail "--dnsmasq-version requires a value"
      DNSMASQ_VERSION="$1"
      shift
      ;;
    --dnsmasq-features)
      shift
      [ $# -gt 0 ] || fail "--dnsmasq-features requires a value"
      DNSMASQ_FEATURES="$1"
      shift
      ;;
    --app-umask)
      shift
      [ $# -gt 0 ] || fail "--app-umask requires an octal value"
      APP_UMASK="$1"
      shift
      ;;
    --fresh-managed-hosts)
      FRESH_MANAGED_HOSTS=true
      shift
      ;;
    --timeout)
      shift
      [ $# -gt 0 ] || fail "--timeout requires a value"
      TIMEOUT_SECONDS="$1"
      shift
      ;;
    --keep)
      KEEP=true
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

case "$TIMEOUT_SECONDS" in
  *[!0-9]*|"") fail "--timeout must be a positive integer" ;;
esac
if [ "$TIMEOUT_SECONDS" -le 0 ]; then
  fail "--timeout must be a positive integer"
fi
case "$APP_UMASK" in
  [0-7][0-7][0-7]|0[0-7][0-7][0-7]) ;;
  *) fail "--app-umask must be 077 or 0077" ;;
esac

require_command docker
require_command curl
require_command jq
require_command tar
require_command install
case "$DNSMASQ_FEATURES" in
  default|dnssec-nftset) ;;
  *) fail "unknown feature profile: $DNSMASQ_FEATURES" ;;
esac
if [ "$DNSMASQ_VERSION" = distro ] && [ "$DNSMASQ_FEATURES" != default ]; then
  fail "distro builds report the package's own features; do not select a source-build profile"
fi
if [ "$DNSMASQ_VERSION" = latest ]; then
  DNSMASQ_VERSION=$(curl -fsSL https://thekelleys.org.uk/dnsmasq/ | sed -n 's/.*LATEST_IS_\([0-9][0-9.]*\).*/\1/p' | head -n 1)
  [ -n "$DNSMASQ_VERSION" ] || fail "could not discover latest upstream dnsmasq version"
  printf 'Latest upstream resolved to: %s\n' "$DNSMASQ_VERSION"
fi
docker info >/dev/null 2>&1 || fail "Docker daemon is not available"

MOUNT_DIR="$(mktemp -d /tmp/dnsmasq-webui-smoke.XXXXXX)"
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

if command -v rsync >/dev/null 2>&1; then
  rsync -a \
    --exclude='leases' \
    --exclude='zz-dnsmasq-webui.conf' \
    --exclude='zz-dnsmasq-webui.hosts' \
    "$SOURCE_DIR/" "$MOUNT_DIR/"
else
  (cd "$SOURCE_DIR" && tar cf - --exclude=leases --exclude=zz-dnsmasq-webui.conf --exclude=zz-dnsmasq-webui.hosts .) | (cd "$MOUNT_DIR" && tar xf -)
fi

# Seed a non-empty overlay before dnsmasq starts. The app must append its conf-file= line and then
# restart/reload dnsmasq; otherwise these names are visible to the API but not resolvable by dnsmasq.
# dnsmasq drops privileges before loading hosts data. These disposable fixtures
# must remain readable even when the caller has umask 0077 (including tar fallback).
find "$MOUNT_DIR" -type d -exec chmod 755 {} +
find "$MOUNT_DIR" -type f -exec chmod 644 {} +
install -m 644 "$SOURCE_DIR/harness/managed-overlay.conf" "$MOUNT_DIR/zz-dnsmasq-webui.conf"
if [ "$FRESH_MANAGED_HOSTS" != true ]; then
  install -m 644 "$SOURCE_DIR/harness/managed-overlay.hosts" "$MOUNT_DIR/zz-dnsmasq-webui.hosts"
fi

# Let Docker reserve an unused subnet instead of competing with the normal
# harness's fixed network. Only the disposable fixture copy is rewritten.
# Ownership labels let the cleanup script verify this external network without
# trusting a retained Compose file.
docker network create \
  --label io.dnsmasq-webui.harness=smoke \
  --label "io.dnsmasq-webui.project=$PROJECT_NAME" \
  --label "io.dnsmasq-webui.mount=$MOUNT_DIR" \
  "$NETWORK_NAME" >/dev/null
NETWORK_CREATED=true
subnet="$(docker network inspect "$NETWORK_NAME" | jq -er '.[0].IPAM.Config[] | select(.Subnet | contains(":") | not) | .Subnet')"
network_address="${subnet%/*}"
prefix_length="${subnet#*/}"
if [ "$prefix_length" -gt 24 ] || [ "${network_address##*.}" != 0 ]; then
  fail "Docker allocated $subnet; the DHCP smoke fixtures require an IPv4 subnet of /24 or larger"
fi
network_prefix="${network_address%.*}"
DNS_ADDRESS="$network_prefix.2"
find "$MOUNT_DIR" -type f -exec sed -i "s/172\\.28\\.0\\./$network_prefix./g" {} +

# Render a standalone config so all later commands use the same mount and
# build version. Publish an ephemeral loopback port and discover it after up.
base_config="$MOUNT_DIR/compose.base.json"
smoke_config="$MOUNT_DIR/compose.smoke.json"
TESTDATA_MOUNT="$MOUNT_DIR" DNSMASQ_VERSION="$DNSMASQ_VERSION" DNSMASQ_FEATURES="$DNSMASQ_FEATURES" DNSMASQ_WEBUI_TEST_UMASK="$APP_UMASK" DNSMASQ_WEBUI_TEST_PATH_BASE="$TEST_PATH_BASE" DNSMASQ_WEBUI_TEST_ENVIRONMENT="$TEST_ENVIRONMENT" DNSMASQ_WEBUI_BROWSER_STATUS_FAULT_MARKER="$BROWSER_STATUS_FAULT_MARKER" \
  docker compose -p "$PROJECT_NAME" -f "$COMPOSE_FILE" config --format json > "$base_config"
jq --arg network "$NETWORK_NAME" --arg address "$DNS_ADDRESS" \
  --arg image "$PROJECT_NAME-app" --arg project "$PROJECT_NAME" --arg mount "$MOUNT_DIR" '
  .networks.testnet = {name: $network, external: true} |
  .services.app.image = $image |
  .services.app.build = ((.services.app.build // {}) |
    .labels = ((.labels // {}) + {
      "io.dnsmasq-webui.harness": "smoke",
      "io.dnsmasq-webui.project": $project,
      "io.dnsmasq-webui.mount": $mount
    })) |
  .services.app.labels = ((.services.app.labels // {}) + {
    "io.dnsmasq-webui.harness": "smoke",
    "io.dnsmasq-webui.project": $project,
    "io.dnsmasq-webui.mount": $mount
  }) |
  .services.app.networks.testnet.ipv4_address = $address |
  .services.app.ports = [{target: 8080, published: "0", host_ip: "127.0.0.1", protocol: "tcp"}]
' "$base_config" > "$smoke_config"
rm "$base_config"
COMPOSE_FILE="$smoke_config"

echo "Starting isolated Docker harness ($PROJECT_NAME)..."
STARTED=true
docker compose -p "$PROJECT_NAME" -f "$COMPOSE_FILE" build app
version_output=$(docker compose -p "$PROJECT_NAME" -f "$COMPOSE_FILE" run --rm --no-deps --entrypoint dnsmasq app --version)
printf '%s\n' "$version_output"
installed_version=$(printf '%s\n' "$version_output" | sed -n 's/^Dnsmasq version \([0-9][0-9.]*\).*/\1/p' | head -n 1)
[ -n "$installed_version" ] || fail "could not identify the built daemon version"
if [ "$DNSMASQ_VERSION" != distro ] && [ "$installed_version" != "$DNSMASQ_VERSION" ]; then
  fail "requested $DNSMASQ_VERSION but image reports $installed_version"
fi
if [ "$DNSMASQ_FEATURES" = dnssec-nftset ]; then
  printf '%s\n' "$version_output" | grep -Eq '(^|[[:space:]])DNSSEC([[:space:]]|$)' || fail "feature build lacks DNSSEC"
  printf '%s\n' "$version_output" | grep -Eq '(^|[[:space:]])nftset([[:space:]]|$)' || fail "feature build lacks nftset"
fi
# A distro lane must never bypass the application's minimum version. Verify
# rejection if the packaged daemon is older, otherwise run the full DNS smoke.
if [ "$DNSMASQ_VERSION" = distro ] && ! printf '%s\n' "$installed_version" | awk -F. '{ exit ($1 > 2 || ($1 == 2 && $2 >= 91)) ? 0 : 1 }'; then
  docker compose -p "$PROJECT_NAME" -f "$COMPOSE_FILE" up -d --no-build app
  app_id=$(docker compose -p "$PROJECT_NAME" -f "$COMPOSE_FILE" ps -a -q app)
  elapsed=0
  while [ "$elapsed" -lt "$TIMEOUT_SECONDS" ]; do
    state=$(docker inspect --format '{{.State.Status}}' "$app_id")
    if [ "$state" = exited ]; then
      exit_code=$(docker inspect --format '{{.State.ExitCode}}' "$app_id")
      [ "$exit_code" -ne 0 ] || fail "unsupported daemon unexpectedly exited successfully"
      docker compose -p "$PROJECT_NAME" -f "$COMPOSE_FILE" logs --no-color app | grep -F 'below minimum 2.91' >/dev/null || fail "app exited for a reason other than minimum version"
      printf 'Smoke test passed: distro dnsmasq %s is correctly rejected below minimum 2.91.\n' "$installed_version"
      exit 0
    fi
    sleep 2
    elapsed=$((elapsed + 2))
  done
  fail "app did not reject unsupported distro version"
fi
docker compose -p "$PROJECT_NAME" -f "$COMPOSE_FILE" up -d --no-build
URL="http://$(docker compose -p "$PROJECT_NAME" -f "$COMPOSE_FILE" port app 8080)"

wait_for_ready

# The entrypoint sets this before exec'ing dotnet, so it verifies the application process—not
# the host shell—ran with the restrictive umask. A fresh managed Hosts file is created by the
# application's startup transaction and must still be readable by dnsmasq.
actual_umask="$(docker compose -p "$PROJECT_NAME" -f "$COMPOSE_FILE" exec -T app cat /tmp/dnsmasq-webui-test-umask)"
case "$actual_umask" in
  *"$APP_UMASK"*) ;;
  *) fail "container application did not inherit requested umask $APP_UMASK (reported '$actual_umask')" ;;
esac
if [ "$FRESH_MANAGED_HOSTS" = true ]; then
  managed_mode="$(docker compose -p "$PROJECT_NAME" -f "$COMPOSE_FILE" exec -T app stat -c %a /data/zz-dnsmasq-webui.hosts)"
  [ "$managed_mode" = 644 ] || fail "new managed Hosts file has mode $managed_mode, expected 644 under application umask $APP_UMASK"
fi

config_set="$(get_json "/api/config/set")"
expected_files="$(printf '%s\n' \
  /data/dnsmasq-test.conf \
  /data/dnsmasq.d/01-other.conf \
  /data/dnsmasq.d/02-servers.conf \
  /data/dnsmasq.d/03-more.conf \
  /data/dnsmasq.d/dhcp.conf \
  /data/zz-dnsmasq-webui.conf)"
actual_files="$(printf '%s' "$config_set" | jq -r '.files[].path')"
if [ "$actual_files" != "$expected_files" ]; then
  echo "Expected config load order:" >&2
  echo "$expected_files" >&2
  echo "Actual config load order:" >&2
  echo "$actual_files" >&2
  fail "config include order does not put the managed overlay last"
fi

status="$(get_json "/api/status")"
if [ "$DNSMASQ_FEATURES" = dnssec-nftset ]; then
  printf '%s' "$status" | jq -e '.dnsmasqSupportsDnssec == true' >/dev/null || fail "API does not report DNSSEC capability"
  docker compose -p "$PROJECT_NAME" -f "$COMPOSE_FILE" exec -T app \
    dnsmasq --test --conf-file=/data/harness/dnssec-nftset.conf >/dev/null || fail "feature-enabled daemon rejects capability fixture"
elif [ "$DNSMASQ_VERSION" != distro ]; then
  printf '%s' "$status" | jq -e '.dnsmasqSupportsDnssec == false' >/dev/null || fail "default upstream build unexpectedly reports DNSSEC"
  if docker compose -p "$PROJECT_NAME" -f "$COMPOSE_FILE" exec -T app \
    dnsmasq --test --conf-file=/data/harness/dnssec-nftset.conf >/dev/null 2>&1; then
    fail "default build accepted a fixture requiring omitted compile capabilities"
  fi
fi
if ! printf '%s' "$status" | jq -e \
  --arg managedHosts /data/zz-dnsmasq-webui.hosts \
  --arg startupAddress '/startup-overlay.smoke.test/192.0.2.61' \
  '.dnsmasqStatus == "active" and
   .managedHostsPathExists == true and
   (.addnHostsPaths | index($managedHosts) != null) and
   (.effectiveConfig.addressValues | index($startupAddress) != null)' >/dev/null; then
  fail "status endpoint does not expose the seeded managed overlay as effective"
fi

sources="$(get_json "/api/hosts/sources")"
if ! printf '%s' "$sources" | jq -e \
  --arg managedHosts /data/zz-dnsmasq-webui.hosts \
  --arg firstHosts /data/hosts \
  --arg secondHosts /data/hosts.extra \
  'any(.[]; .sourceKind == "Managed" and .path == $managedHosts and .isActive == true) and
   any(.[]; .sourceKind == "AddnHosts" and .path == $firstHosts and .isActive == true) and
   any(.[]; .sourceKind == "AddnHosts" and .path == $secondHosts and .isActive == true)' >/dev/null; then
  fail "Hosts source inventory is incomplete or reports an inactive managed source"
fi

if [ "$FRESH_MANAGED_HOSTS" != true ]; then
  unified_hosts="$(get_json "/api/hosts/unified")"
  if ! printf '%s' "$unified_hosts" | jq -e \
    'any(.[]; .sourceKind == "Managed" and .isActive == true and (.names | index("startup-host.smoke.test") != null))' >/dev/null; then
    fail "unified Hosts endpoint does not contain the active managed host"
  fi
fi

docker compose -p "$PROJECT_NAME" -f "$COMPOSE_FILE" exec -T app \
  dnsmasq --test --conf-file=/data/dnsmasq-test.conf >/dev/null || fail "dnsmasq rejects the effective configuration"

wait_for_dns_answer startup-overlay.smoke.test 192.0.2.61
if [ "$FRESH_MANAGED_HOSTS" != true ]; then
  wait_for_dns_answer startup-host.smoke.test 192.0.2.62
fi

echo "Smoke test passed: managed overlay is active in dnsmasq, config load order is correct, Hosts sources are authoritative, and the app process used umask $APP_UMASK."
