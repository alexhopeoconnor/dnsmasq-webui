#!/bin/sh
# Genuine-systemd installer acceptance test (OPT-IN, DISPOSABLE VM ONLY).
#
# This test is deliberately not part of scripts/test-shell.sh. It mutates real
# system units, a real /opt install and a real dnsmasq fixture. It must only run
# as root inside a disposable VM whose marker file was created by the test
# harness. See testdata/installer-systemd/README.md.
set -eu

SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
DEFAULT_REPO_DIR=$(CDPATH= cd -- "$SCRIPT_DIR/.." && pwd)

REPO_DIR=""
FIXTURES=""
EVIDENCE_DIR=/var/tmp/dnsmasq-webui-systemd-evidence
WORK_ROOT=/var/tmp/dnsmasq-webui-systemd-work
CANDIDATE_ZIP=""
PREVIOUS_ZIP=""
CASES=""
KEEP=0

APP_PORT=${APP_PORT:-18080}
WAIT_HTTP_SECONDS=${WAIT_HTTP_SECONDS:-90}
WAIT_DNS_SECONDS=${WAIT_DNS_SECONDS:-60}
INSTALLER_WALL_TIMEOUT=${INSTALLER_WALL_TIMEOUT:-120}
INSTALL_DIR=/opt/dnsmasq-webui
UNIT=/etc/systemd/system/dnsmasq-webui.service
ENV_FILE=/etc/default/dnsmasq-webui
CONF_DIR=/etc/dnsmasq-webui-test
CUSTOM_USER=dnsmasq-webui-svc
CUSTOM_GROUP=dnsmasq-webui-svc
STARTUP_DIR=.dnsmasq-webui-startup
ALL_CASES="active-enabled inactive-enabled inactive-disabled custom-account rollback-exit rollback-missing-receipt rollback-stale-receipt rollback-timeout"

usage() {
  cat <<'USAGE'
Usage: test-install-systemd.sh --candidate-zip PATH --previous-zip PATH [options]

Runs the installer upgrade/rollback matrix against a real systemd PID 1 and a
real disposable dnsmasq fixture. Requires root inside a disposable VM.

Options:
  --repo-dir DIR          Checkout containing scripts/install.sh (default: parent of this script)
  --fixtures DIR          Fixture directory (default: REPO_DIR/testdata/installer-systemd)
  --candidate-zip PATH    Genuine candidate dnsmasq-webui-linux-x64.zip
  --previous-zip PATH     Genuine v0.0.10 dnsmasq-webui-linux-x64.zip
  --evidence-dir DIR      Evidence output (default: /var/tmp/dnsmasq-webui-systemd-evidence)
  --case NAME             Run one case; may be repeated. Cases: active-enabled,
                          inactive-enabled, inactive-disabled, custom-account,
                          rollback-exit, rollback-missing-receipt,
                          rollback-stale-receipt, rollback-timeout
  --keep                  Keep the disposable work directory for diagnosis
  -h, --help              Show this help
USAGE
}

fail() {
  printf 'FAIL: %s\n' "$*" >&2
  exit 1
}

log() {
  printf '%s %s\n' "$(date -u '+%Y-%m-%dT%H:%M:%SZ')" "$*"
}

while [ $# -gt 0 ]; do
  case "$1" in
    --repo-dir) shift; [ $# -gt 0 ] || fail "--repo-dir requires a value"; REPO_DIR=$1 ;;
    --fixtures) shift; [ $# -gt 0 ] || fail "--fixtures requires a value"; FIXTURES=$1 ;;
    --candidate-zip) shift; [ $# -gt 0 ] || fail "--candidate-zip requires a value"; CANDIDATE_ZIP=$1 ;;
    --previous-zip) shift; [ $# -gt 0 ] || fail "--previous-zip requires a value"; PREVIOUS_ZIP=$1 ;;
    --evidence-dir) shift; [ $# -gt 0 ] || fail "--evidence-dir requires a value"; EVIDENCE_DIR=$1 ;;
    --case) shift; [ $# -gt 0 ] || fail "--case requires a value"; CASES="${CASES}${CASES:+ }$1" ;;
    --keep) KEEP=1 ;;
    -h|--help) usage; exit 0 ;;
    *) fail "unknown argument: $1" ;;
  esac
  shift
done

[ -n "$REPO_DIR" ] || REPO_DIR=$DEFAULT_REPO_DIR
[ -n "$FIXTURES" ] || FIXTURES=$REPO_DIR/testdata/installer-systemd
[ -n "$CASES" ] || CASES=$ALL_CASES

# Hard guard: never touch a workstation or a normal test container.
[ "$(id -u)" -eq 0 ] || fail "run as root inside the disposable VM"
[ -d /run/systemd/system ] || fail "/run/systemd/system is absent; real systemd is required"
[ "$(ps -p 1 -o comm=)" = systemd ] || fail "PID 1 is not systemd"
[ "${DNSMASQ_WEBUI_TEST_DISPOSABLE_VM:-}" = 1 ] || fail "set DNSMASQ_WEBUI_TEST_DISPOSABLE_VM=1"
[ -f /var/lib/dnsmasq-webui-disposable-vm ] || fail "disposable VM marker is missing"
[ -x "$REPO_DIR/scripts/install.sh" ] || fail "missing scripts/install.sh under $REPO_DIR"
[ -f "$CANDIDATE_ZIP" ] || fail "candidate zip not found: $CANDIDATE_ZIP"
[ -f "$PREVIOUS_ZIP" ] || fail "previous zip not found: $PREVIOUS_ZIP"
[ -d "$FIXTURES" ] || fail "fixture directory not found: $FIXTURES"

WORK_DIR="$WORK_ROOT.$$"
CASE_DIR=""
RELEASE_PID=""
CASE_FAILED=0
REAL_USER=${REAL_USER:-$(id -u)}

cleanup() {
  status=$?
  trap - 0
  set +e
  systemctl stop dnsmasq-webui.service 2>/dev/null || true
  systemctl stop dnsmasq-fixture.service 2>/dev/null || true
  if [ -n "$RELEASE_PID" ]; then
    kill "$RELEASE_PID" 2>/dev/null || true
    wait "$RELEASE_PID" 2>/dev/null || true
  fi
  if [ -f "$WORK_DIR/hosts.before" ]; then
    cp "$WORK_DIR/hosts.before" /etc/hosts 2>/dev/null || true
  fi
  rm -f /usr/local/share/ca-certificates/dnsmasq-webui-installer-test.crt
  update-ca-certificates >/dev/null 2>&1 || true
  if [ -f "$WORK_DIR/release-fixture.log" ]; then
    cp "$WORK_DIR/release-fixture.log" "$EVIDENCE_DIR/release-fixture.log" 2>/dev/null || true
  fi
  rm -f /etc/sudoers.d/dnsmasq-webui-fixture
  userdel "$CUSTOM_USER" >/dev/null 2>&1 || true
  groupdel "$CUSTOM_GROUP" >/dev/null 2>&1 || true
  rm -rf /var/lib/dnsmasq-webui-svc
  if [ "$KEEP" = 1 ]; then
    printf 'Kept disposable work directory: %s\n' "$WORK_DIR" >&2
  else
    rm -rf "$WORK_DIR"
  fi
  exit "$status"
}
trap cleanup 0 HUP INT TERM

mkdir -p "$EVIDENCE_DIR" "$WORK_DIR"
chmod 0755 "$EVIDENCE_DIR"
: > "$EVIDENCE_DIR/SUMMARY.txt"

hash_file() {
  sha256sum "$1" | awk '{print $1}'
}

is_active() {
  systemctl is-active dnsmasq-webui.service 2>/dev/null || true
}

is_enabled() {
  systemctl is-enabled dnsmasq-webui.service 2>/dev/null || true
}

service_value() {
  systemctl show dnsmasq-webui.service -p "$1" --value 2>/dev/null || true
}

main_pid() {
  service_value MainPID
}

process_user() {
  pid=$(main_pid)
  case "$pid" in ''|0|*[!0-9]*) return 0 ;; esac
  ps -o user= -p "$pid" 2>/dev/null | tr -d ' '
}

process_exe() {
  pid=$(main_pid)
  case "$pid" in ''|0|*[!0-9]*) return 0 ;; esac
  readlink -f "/proc/$pid/exe" 2>/dev/null || true
}

write_env_file_from() {
  path=$1
  source_file=$2
  : > "$path"
  while IFS= read -r line || [ -n "$line" ]; do
    [ -n "$line" ] || continue
    key=${line%%=*}
    value=${line#*=}
    escaped=$(printf '%s' "$value" | sed 's/\\/\\\\/g; s/"/\\"/g')
    printf '%s="%s"\n' "$key" "$escaped" >> "$path"
  done < "$source_file"
  chmod 0644 "$path"
}

common_env_lines() {
  if [ "${BASELINE_USER:-root}" = custom ]; then
    restart_command='sudo -n /usr/local/sbin/restart-dnsmasq-fixture'
    reload_command='sudo -n /usr/local/sbin/reload-dnsmasq-fixture'
  else
    restart_command='/usr/local/sbin/restart-dnsmasq-fixture'
    reload_command='/usr/local/sbin/reload-dnsmasq-fixture'
  fi
  printf '%s\n' \
    "ASPNETCORE_URLS=http://127.0.0.1:$APP_PORT" \
    "Dnsmasq__MainConfigPath=$CONF_DIR/dnsmasq-fixture.conf" \
    "Dnsmasq__ManagedFilesDirectory=$CONF_DIR" \
    "Dnsmasq__RestartCommand=$restart_command" \
    "Dnsmasq__ReloadCommand=$reload_command" \
    "Dnsmasq__ValidateCommand=dnsmasq --test --conf-file=\"{{MainConfigPath}}\"" \
    "Dnsmasq__StatusCommand=systemctl is-active --quiet dnsmasq-fixture.service" \
    "Dnsmasq__StatusShowCommand=systemctl status dnsmasq-fixture.service --no-pager" \
    "Dnsmasq__LogsCommand=true" \
    "Dnsmasq__VersionCommand=dnsmasq --version" \
    "Dnsmasq__MinimumVersion=2.91" \
    "Dnsmasq__EnforceMinimumVersion=true" \
    "RuntimeOverrides__FilePath=$CONF_DIR/external-overrides.json" \
    'CustomSetting=retain me' \
    'Application__ApplicationTitle=Preserved system install'
}

write_baseline_env() {
  common_env_lines > "$WORK_DIR/env.lines"
  write_env_file_from "$ENV_FILE" "$WORK_DIR/env.lines"
}

write_baseline_unit() {
  user_lines=""
  if [ "${BASELINE_USER:-root}" = custom ]; then
    user_lines="User=$CUSTOM_USER
Group=$CUSTOM_GROUP"
  fi
  cat > "$UNIT" <<EOF
[Unit]
Description=dnsmasq-webui - Web UI for dnsmasq
After=network-online.target
Wants=network-online.target

[Service]
Type=exec
WorkingDirectory=$INSTALL_DIR
ExecStart=$INSTALL_DIR/DnsmasqWebUI
EnvironmentFile=$ENV_FILE
Restart=on-failure
RestartSec=5
$user_lines

[Install]
WantedBy=multi-user.target
EOF
  chmod 0644 "$UNIT"
}

install_fixture_services() {
  systemctl stop dnsmasq.service 2>/dev/null || true
  systemctl disable dnsmasq.service 2>/dev/null || true
  install -m 0644 "$FIXTURES/dnsmasq-fixture.service" /etc/systemd/system/dnsmasq-fixture.service
  install -m 0755 "$FIXTURES/restart-dnsmasq-fixture" /usr/local/sbin/restart-dnsmasq-fixture
  install -m 0755 "$FIXTURES/reload-dnsmasq-fixture" /usr/local/sbin/reload-dnsmasq-fixture
  install -m 0755 "$FIXTURES/slow-restart-dnsmasq-fixture" /usr/local/sbin/slow-restart-dnsmasq-fixture
  install -m 0755 "$FIXTURES/write-stale-receipt" /usr/local/sbin/write-stale-receipt
  install -m 0755 "$FIXTURES/observe-installer-receipt" /usr/local/sbin/observe-installer-receipt
  install -d -m 0700 /var/lib/sudo
  systemctl daemon-reload
}

reset_case() {
  systemctl stop dnsmasq-webui.service 2>/dev/null || true
  systemctl disable dnsmasq-webui.service 2>/dev/null || true
  rm -f "$UNIT"
  rm -rf /etc/systemd/system/dnsmasq-webui.service.d
  rm -f "$ENV_FILE"
  rm -rf "$INSTALL_DIR" /opt/.dnsmasq-webui-backup.* /opt/.dnsmasq-webui-failed.*
  rm -f /etc/sudoers.d/dnsmasq-webui-fixture
  rm -rf /var/lib/dnsmasq-webui-receipt-observation
  systemctl reset-failed dnsmasq-webui.service 2>/dev/null || true
  systemctl daemon-reload

  rm -rf "$CONF_DIR"
  install -d -m 0755 "$CONF_DIR"
  install -m 0644 "$FIXTURES/dnsmasq-fixture.conf" "$CONF_DIR/dnsmasq-fixture.conf"
  install -m 0644 "$FIXTURES/zz-dnsmasq-webui.conf" "$CONF_DIR/zz-dnsmasq-webui.conf"
  install -m 0644 "$FIXTURES/zz-dnsmasq-webui.hosts" "$CONF_DIR/zz-dnsmasq-webui.hosts"
  printf '{"Logging":{"LogLevel":{"Default":"Information"}}}\n' > "$CONF_DIR/external-overrides.json"
  chmod 0644 "$CONF_DIR/external-overrides.json"
  rm -f /var/log/dnsmasq-fixture.log
  touch /var/log/dnsmasq-fixture.log
  chmod 0644 /var/log/dnsmasq-fixture.log

  systemctl reset-failed dnsmasq-fixture.service 2>/dev/null || true
  systemctl restart dnsmasq-fixture.service
  wait_dns
}

extract_archives() {
  mkdir -p "$WORK_DIR/candidate" "$WORK_DIR/previous"
  unzip -q "$CANDIDATE_ZIP" -d "$WORK_DIR/candidate"
  unzip -q "$PREVIOUS_ZIP" -d "$WORK_DIR/previous"
  [ -x "$WORK_DIR/candidate/DnsmasqWebUI" ] || fail "candidate archive has no executable"
  [ -x "$WORK_DIR/previous/DnsmasqWebUI" ] || fail "previous archive has no executable"
  CANDIDATE_BINARY_SHA=$(hash_file "$WORK_DIR/candidate/DnsmasqWebUI")
  PREVIOUS_BINARY_SHA=$(hash_file "$WORK_DIR/previous/DnsmasqWebUI")
  # v0.0.10 has no side-effect-free --version path. Never execute it merely to
  # obtain a version string; it is exercised as a real service instead.
  CANDIDATE_VERSION=$("$WORK_DIR/candidate/DnsmasqWebUI" --version)
  case "$CANDIDATE_VERSION" in 'dnsmasq-webui '*) ;; *) fail "unexpected candidate version: $CANDIDATE_VERSION" ;; esac
}

write_release_json() {
  tag=$1
  file=$2
  size=$(stat -c %s "$CANDIDATE_ZIP")
  [ "$tag" = v0.0.10 ] && size=$(stat -c %s "$PREVIOUS_ZIP")
  cat > "$file" <<EOF
{"tag_name":"$tag","name":"dnsmasq-webui $tag","assets":[{"name":"dnsmasq-webui-linux-x64.zip","size":$size,"browser_download_url":"https://fixture.invalid/$tag.zip"}]}
EOF
}

prepare_release_fixture() {
  root="$WORK_DIR/release-root"
  mkdir -p "$root/repos/alexhopeoconnor/dnsmasq-webui/releases/tags"
  cp "$PREVIOUS_ZIP" "$root/v0.0.10.zip"
  cp "$CANDIDATE_ZIP" "$root/v0.0.11.zip"
  write_release_json v0.0.10 "$root/repos/alexhopeoconnor/dnsmasq-webui/releases/tags/v0.0.10"
  write_release_json v0.0.11 "$root/repos/alexhopeoconnor/dnsmasq-webui/releases/tags/v0.0.11"
  cp "$root/repos/alexhopeoconnor/dnsmasq-webui/releases/tags/v0.0.11" "$root/repos/alexhopeoconnor/dnsmasq-webui/releases/latest"

  openssl req -x509 -newkey rsa:2048 -nodes -sha256 -days 2 \
    -keyout "$WORK_DIR/ca.key" -out "$WORK_DIR/ca.crt" \
    -subj "/CN=dnsmasq-webui installer acceptance CA" >/dev/null 2>&1
  openssl req -newkey rsa:2048 -nodes -sha256 \
    -keyout "$WORK_DIR/server.key" -out "$WORK_DIR/server.csr" \
    -config "$FIXTURES/release-fixture-openssl.cnf" >/dev/null 2>&1
  openssl x509 -req -sha256 -days 2 \
    -in "$WORK_DIR/server.csr" -CA "$WORK_DIR/ca.crt" -CAkey "$WORK_DIR/ca.key" \
    -CAcreateserial -out "$WORK_DIR/server.crt" \
    -extfile "$FIXTURES/release-fixture-openssl.cnf" -extensions server_ext >/dev/null 2>&1

  install -m 0644 "$WORK_DIR/ca.crt" /usr/local/share/ca-certificates/dnsmasq-webui-installer-test.crt
  update-ca-certificates >/dev/null
  cp /etc/hosts "$WORK_DIR/hosts.before"
  cat >> /etc/hosts <<'HOSTS'

# dnsmasq-webui installer-systemd local release fixture (disposable guest only)
127.0.0.1 api.github.com
127.0.0.1 fixture.invalid
# end dnsmasq-webui installer-systemd fixture
HOSTS

  python3 "$FIXTURES/release-fixture.py" "$root" "$WORK_DIR/server.crt" "$WORK_DIR/server.key" 443 \
    > "$WORK_DIR/release-fixture.log" 2>&1 &
  RELEASE_PID=$!
  i=0
  while [ "$i" -lt 30 ]; do
    if curl -fsS --max-time 3 https://api.github.com/repos/alexhopeoconnor/dnsmasq-webui/releases/tags/v0.0.11 >/dev/null 2>&1; then
      return 0
    fi
    if ! kill -0 "$RELEASE_PID" 2>/dev/null; then
      cat "$WORK_DIR/release-fixture.log" >&2 || true
      fail "local HTTPS release fixture exited"
    fi
    i=$((i + 1))
    sleep 1
  done
  cat "$WORK_DIR/release-fixture.log" >&2 || true
  fail "local HTTPS release fixture did not become ready"
}

install_previous_release() {
  mkdir -p "$INSTALL_DIR"
  cp -a "$WORK_DIR/previous/." "$INSTALL_DIR/"
  chmod 0755 "$INSTALL_DIR"
  chmod 0755 "$INSTALL_DIR/DnsmasqWebUI"
  jq '.Application.ApplicationTitle = "Preserved system install"' \
    "$INSTALL_DIR/appsettings.json" > "$WORK_DIR/appsettings.tmp"
  mv "$WORK_DIR/appsettings.tmp" "$INSTALL_DIR/appsettings.json"

  write_baseline_env
  write_baseline_unit
  systemctl daemon-reload
  systemctl enable dnsmasq-webui.service >/dev/null 2>&1

  if [ "${BASELINE_USER:-root}" = custom ]; then
    if ! id "$CUSTOM_USER" >/dev/null 2>&1; then
      getent group "$CUSTOM_GROUP" >/dev/null 2>&1 || groupadd --system "$CUSTOM_GROUP"
      useradd --system --gid "$CUSTOM_GROUP" --home-dir /var/lib/dnsmasq-webui-svc \
        --shell /usr/sbin/nologin "$CUSTOM_USER"
    fi
    install -d -o "$CUSTOM_USER" -g "$CUSTOM_GROUP" -m 0700 /var/lib/dnsmasq-webui-svc
    chown -R "$CUSTOM_USER:$CUSTOM_GROUP" "$INSTALL_DIR" "$CONF_DIR"
    chmod 0755 "$INSTALL_DIR"
    cat > /etc/sudoers.d/dnsmasq-webui-fixture <<SUDO
$CUSTOM_USER ALL=(root) NOPASSWD: /usr/local/sbin/restart-dnsmasq-fixture, /usr/local/sbin/reload-dnsmasq-fixture
SUDO
    chmod 0440 /etc/sudoers.d/dnsmasq-webui-fixture
    visudo -cf /etc/sudoers.d/dnsmasq-webui-fixture >/dev/null
  fi

  if [ "${BASELINE_STATE:-active}" != inactive ] && [ "${BASELINE_STATE:-active}" != disabled ]; then
    systemctl start dnsmasq-webui.service
    wait_http_root
  else
    systemctl start dnsmasq-webui.service
    wait_http_root
    systemctl stop dnsmasq-webui.service
  fi
  if [ "${BASELINE_STATE:-active}" = disabled ]; then
    systemctl disable dnsmasq-webui.service >/dev/null 2>&1
  fi
}

wait_http_root() {
  deadline=$(( $(date +%s) + WAIT_HTTP_SECONDS ))
  while [ "$(date +%s)" -lt "$deadline" ]; do
    if curl -fsS --max-time 2 "http://127.0.0.1:$APP_PORT/" >/dev/null 2>&1; then
      return 0
    fi
    sleep 1
  done
  journalctl -u dnsmasq-webui.service -n 80 --no-pager >&2 || true
  fail "application HTTP did not become ready before the ${WAIT_HTTP_SECONDS}s deadline"
}

wait_http_ready() {
  deadline=$(( $(date +%s) + WAIT_HTTP_SECONDS ))
  while [ "$(date +%s)" -lt "$deadline" ]; do
    if curl -fsS --max-time 2 "http://127.0.0.1:$APP_PORT/healthz/ready" >/dev/null 2>&1; then
      return 0
    fi
    sleep 1
  done
  journalctl -u dnsmasq-webui.service -n 80 --no-pager >&2 || true
  return 1
}

wait_dns() {
  deadline=$(( $(date +%s) + WAIT_DNS_SECONDS ))
  while [ "$(date +%s)" -lt "$deadline" ]; do
    answer=$(dig +time=1 +tries=1 +short @127.0.0.1 upgrade-fixture.test 2>/dev/null | head -n1 || true)
    if [ "$answer" = "192.0.2.88" ]; then
      return 0
    fi
    sleep 1
  done
  journalctl -u dnsmasq-fixture.service -n 80 --no-pager >&2 || true
  fail "dnsmasq fixture did not answer upgrade-fixture.test before the ${WAIT_DNS_SECONDS}s deadline"
}

probe_http() {
  file=$1
  code=$(curl -sS -o "$WORK_DIR/http-body.txt" -w '%{http_code}' --max-time 5 \
    "http://127.0.0.1:$APP_PORT/healthz/ready" 2>/dev/null || true)
  {
    printf 'healthz_status=%s\n' "$code"
    printf 'healthz_body=%s\n' "$(cat "$WORK_DIR/http-body.txt" 2>/dev/null || true)"
    printf 'root_status=%s\n' "$(curl -sS -o /dev/null -w '%{http_code}' --max-time 5 "http://127.0.0.1:$APP_PORT/" 2>/dev/null || true)"
  } > "$file"
}

probe_dns() {
  file=$1
  {
    printf 'query=upgrade-fixture.test\n'
    printf 'answer=%s\n' "$(dig +time=1 +tries=1 +short @127.0.0.1 upgrade-fixture.test 2>/dev/null | head -n1 || true)"
  } > "$file"
}

snapshot() {
  file=$1
  {
    printf 'active=%s\n' "$(is_active)"
    printf 'enabled=%s\n' "$(is_enabled)"
    printf 'main_pid=%s\n' "$(main_pid)"
    printf 'process_user=%s\n' "$(process_user)"
    printf 'process_exe=%s\n' "$(process_exe)"
    [ -f "$UNIT" ] && printf 'unit_sha=%s\n' "$(hash_file "$UNIT")"
    [ -f "$INSTALL_DIR/DnsmasqWebUI" ] && printf 'binary_sha=%s\n' "$(hash_file "$INSTALL_DIR/DnsmasqWebUI")"
    [ -f "$INSTALL_DIR/appsettings.json" ] && printf 'appsettings_sha=%s\n' "$(hash_file "$INSTALL_DIR/appsettings.json")"
    [ -f "$ENV_FILE" ] && printf 'env_sha=%s\n' "$(hash_file "$ENV_FILE")"
    [ -f "$CONF_DIR/external-overrides.json" ] && printf 'overrides_sha=%s\n' "$(hash_file "$CONF_DIR/external-overrides.json")"
    systemctl show dnsmasq-webui.service \
      -p ActiveState,SubState,UnitFileState,MainPID,User,Group,WorkingDirectory,ExecStart,Type,FragmentPath \
      2>/dev/null || true
    printf 'startup_probe=%s\n' "$([ -e "$INSTALL_DIR/$STARTUP_DIR" ] && echo present || echo absent)"
    printf 'backups=%s\n' "$(find /opt -maxdepth 1 -type d -name '.dnsmasq-webui-backup.*' -printf '%f\n' 2>/dev/null | sort | tr '\n' ' ')"
    printf 'failed_candidates=%s\n' "$(find /opt -maxdepth 1 -type d -name '.dnsmasq-webui-failed.*' -printf '%f\n' 2>/dev/null | sort | tr '\n' ' ')"
  } > "$file"
}

assert_eq() {
  name=$1
  expected=$2
  actual=$3
  if [ "$expected" = "$actual" ]; then
    printf 'PASS %s: %s\n' "$name" "$actual" >> "$CASE_DIR/assertions.txt"
  else
    printf 'FAIL %s: expected [%s], got [%s]\n' "$name" "$expected" "$actual" >> "$CASE_DIR/assertions.txt"
    printf 'FAIL %s: expected [%s], got [%s]\n' "$name" "$expected" "$actual" >&2
    return 1
  fi
}

assert_contains() {
  name=$1
  needle=$2
  file=$3
  if grep -Fq "$needle" "$file"; then
    printf 'PASS %s: found [%s]\n' "$name" "$needle" >> "$CASE_DIR/assertions.txt"
  else
    printf 'FAIL %s: missing [%s] in %s\n' "$name" "$needle" "$file" >> "$CASE_DIR/assertions.txt"
    return 1
  fi
}

assert_not_contains() {
  name=$1
  needle=$2
  file=$3
  if grep -Fq "$needle" "$file"; then
    printf 'FAIL %s: unexpectedly found [%s] in %s\n' "$name" "$needle" "$file" >> "$CASE_DIR/assertions.txt"
    return 1
  fi
  printf 'PASS %s: absent [%s]\n' "$name" "$needle" >> "$CASE_DIR/assertions.txt"
}

assert_unit_unchanged() {
  assert_eq unit-sha "$UNIT_SHA_BEFORE" "$(hash_file "$UNIT")"
  if [ -n "${DROPIN_SHA_BEFORE:-}" ]; then
    assert_eq dropin-sha "$DROPIN_SHA_BEFORE" "$(hash_file "$DROPIN")"
  fi
}

assert_settings_unchanged() {
  assert_eq appsettings-sha "$SETTINGS_SHA_BEFORE" "$(hash_file "$INSTALL_DIR/appsettings.json")"
  assert_eq overrides-sha "$OVERRIDES_SHA_BEFORE" "$(hash_file "$CONF_DIR/external-overrides.json")"
}

assert_candidate_installed() {
  assert_eq candidate-binary-sha "$CANDIDATE_BINARY_SHA" "$(hash_file "$INSTALL_DIR/DnsmasqWebUI")"
  installed_version=$("$INSTALL_DIR/DnsmasqWebUI" --version)
  case "$installed_version" in
    'dnsmasq-webui 0.0.11'*) ;;
    *) printf 'FAIL unexpected installed version: %s\n' "$installed_version" >> "$CASE_DIR/assertions.txt"; return 1 ;;
  esac
  printf 'PASS installed-version: %s\n' "$installed_version" >> "$CASE_DIR/assertions.txt"
  [ -f "$INSTALL_DIR/bundled-defaults/appsettings.json" ] || { printf 'FAIL bundled defaults missing\n' >> "$CASE_DIR/assertions.txt"; return 1; }
  [ ! -e "$INSTALL_DIR/$STARTUP_DIR" ] || { printf 'FAIL startup probe was not removed\n' >> "$CASE_DIR/assertions.txt"; return 1; }
}

assert_previous_restored() {
  assert_eq previous-binary-sha "$PREVIOUS_BINARY_SHA" "$(hash_file "$INSTALL_DIR/DnsmasqWebUI")"
  assert_settings_unchanged
  assert_eq env-sha "$ENV_SHA_BEFORE" "$(hash_file "$ENV_FILE")"
}

remove_managed_overlay() {
  # Force the candidate's startup overlay to create the managed config and
  # invoke RestartCommand. Keep the managed hosts file so the seeded
  # upgrade-fixture.test record survives and the post-restart DNS probe proves
  # the newly-created config really points dnsmasq at that hosts file. The old
  # daemon keeps its already-loaded records until the candidate restarts it.
  rm -f "$CONF_DIR/zz-dnsmasq-webui.conf"
}

add_receipt_observer() {
  OBSERVER_DIR=/var/lib/dnsmasq-webui-receipt-observation
  OBSERVER_DROPIN=/etc/systemd/system/dnsmasq-webui.service.d/receipt-observer.conf
  rm -rf "$OBSERVER_DIR"
  mkdir -p "$(dirname "$OBSERVER_DROPIN")"
  cat > "$OBSERVER_DROPIN" <<EOF
[Service]
ExecStartPost=+/usr/local/sbin/observe-installer-receipt
EOF
  chmod 0644 "$OBSERVER_DROPIN"
  systemctl daemon-reload
  OBSERVER_DROPIN_SHA=$(hash_file "$OBSERVER_DROPIN")
}

assert_receipt_observation() {
  [ -d "$OBSERVER_DIR" ] || fail "receipt observer did not create $OBSERVER_DIR"
  [ -f "$OBSERVER_DIR/token" ] || fail "receipt observer did not capture token"
  [ -f "$OBSERVER_DIR/ready" ] || fail "receipt observer did not capture genuine ready receipt"
  [ -f "$OBSERVER_DIR/main_pid_at_ready" ] || fail "receipt observer did not capture MainPID"
  [ ! -e "$OBSERVER_DIR/timeout" ] || fail "receipt observer timed out"
  [ ! -e "$OBSERVER_DIR/race" ] || fail "receipt observer lost the ready file"
  token=$(cat "$OBSERVER_DIR/token")
  ready=$(cat "$OBSERVER_DIR/ready")
  observed_pid=$(cat "$OBSERVER_DIR/main_pid_at_ready")
  start_pid=$(cat "$OBSERVER_DIR/main_pid_at_start")
  ready_token=$(printf '%s\n' "$ready" | awk 'NR == 1 { print $1 }')
  ready_pid=$(printf '%s\n' "$ready" | awk 'NR == 1 { print $2 }')
  assert_eq receipt-token "$token" "$ready_token"
  assert_eq receipt-pid "$observed_pid" "$ready_pid"
  assert_eq receipt-mainpid-current "$(main_pid)" "$observed_pid"
  assert_eq receipt-mainpid-start "$start_pid" "$observed_pid"
  assert_eq receipt-observer-dropin-sha "$OBSERVER_DROPIN_SHA" "$(hash_file "$OBSERVER_DROPIN")"
  mkdir -p "$CASE_DIR/receipt-observation"
  cp -a "$OBSERVER_DIR/." "$CASE_DIR/receipt-observation/"
}

baseline() {
  BASELINE_STATE=$1
  BASELINE_USER=$2
  reset_case
  install_previous_release
  wait_dns
  UNIT_SHA_BEFORE=$(hash_file "$UNIT")
  ENV_SHA_BEFORE=$(hash_file "$ENV_FILE")
  SETTINGS_SHA_BEFORE=$(hash_file "$INSTALL_DIR/appsettings.json")
  OVERRIDES_SHA_BEFORE=$(hash_file "$CONF_DIR/external-overrides.json")
  snapshot "$CASE_DIR/state.before.txt"
  probe_dns "$CASE_DIR/dns.before.txt"
  probe_http "$CASE_DIR/http.before.txt"
  if [ "$BASELINE_STATE" = active ]; then
    assert_eq before-active active "$(is_active)"
    assert_eq before-enabled enabled "$(is_enabled)"
  elif [ "$BASELINE_STATE" = disabled ]; then
    assert_eq before-active inactive "$(is_active)"
    assert_eq before-enabled disabled "$(is_enabled)"
  else
    assert_eq before-active inactive "$(is_active)"
    assert_eq before-enabled enabled "$(is_enabled)"
  fi
  assert_eq before-binary-sha "$PREVIOUS_BINARY_SHA" "$(hash_file "$INSTALL_DIR/DnsmasqWebUI")"
}

run_installer() {
  timeout_s=$1
  shift
  ( cd "$REPO_DIR" && timeout --kill-after=10 "$INSTALLER_WALL_TIMEOUT" \
      env DNSMASQ_INSTALL_STARTUP_TIMEOUT_SECONDS=$timeout_s ./scripts/install.sh "$@" ) \
    > "$CASE_DIR/installer.log" 2>&1
}

collect_case_logs() {
  journalctl -u dnsmasq-webui.service -n 250 --no-pager > "$CASE_DIR/journal-app.txt" 2>&1 || true
  journalctl -u dnsmasq-fixture.service -n 150 --no-pager > "$CASE_DIR/journal-dnsmasq.txt" 2>&1 || true
  snapshot "$CASE_DIR/state.after.txt"
  probe_dns "$CASE_DIR/dns.after.txt"
  probe_http "$CASE_DIR/http.after.txt"
}

case_active_enabled() {
  log "case active-enabled: active+enabled upgrade preserves state"
  baseline active root
  add_receipt_observer
  remove_managed_overlay
  run_installer 30 --system --service --version v0.0.11 \
    --set 'Application__ApplicationTitle=Updated system candidate'
  assert_eq after-active active "$(is_active)"
  assert_eq after-enabled enabled "$(is_enabled)"
  assert_unit_unchanged
  assert_candidate_installed
  assert_settings_unchanged
  assert_contains env-custom 'CustomSetting="retain me"' "$ENV_FILE"
  assert_contains env-title 'Application__ApplicationTitle="Updated system candidate"' "$ENV_FILE"
  wait_http_ready || fail "candidate health endpoint did not become ready"
  wait_dns
  assert_eq candidate-exe "$INSTALL_DIR/DnsmasqWebUI" "$(process_exe)"
  assert_eq candidate-user root "$(process_user)"
  assert_receipt_observation
  backup=$(find /opt -maxdepth 1 -type d -name '.dnsmasq-webui-backup.*' | head -n1)
  [ -n "$backup" ] || fail "previous installation backup missing"
  assert_eq backup-binary-sha "$PREVIOUS_BINARY_SHA" "$(hash_file "$backup/previous/DnsmasqWebUI")"
  collect_case_logs
}

case_inactive_enabled() {
  log "case inactive-enabled: stopped but enabled stays stopped/enabled"
  baseline inactive root
  remove_managed_overlay
  run_installer 30 --system --service --version v0.0.11 \
    --set 'Application__ApplicationTitle=Updated system candidate'
  assert_eq after-active inactive "$(is_active)"
  assert_eq after-enabled enabled "$(is_enabled)"
  assert_unit_unchanged
  assert_candidate_installed
  assert_settings_unchanged
  snapshot "$CASE_DIR/state.after-install.txt"
  systemctl start dnsmasq-webui.service
  wait_http_ready || fail "manually started candidate did not become healthy"
  wait_dns
  assert_eq manual-active active "$(is_active)"
  assert_eq manual-enabled enabled "$(is_enabled)"
  assert_eq manual-user root "$(process_user)"
  collect_case_logs
}

case_inactive_disabled() {
  log "case inactive-disabled: stopped and disabled stays stopped/disabled"
  baseline disabled root
  remove_managed_overlay
  run_installer 30 --system --service --version v0.0.11 \
    --set 'Application__ApplicationTitle=Updated system candidate'
  assert_eq after-active inactive "$(is_active)"
  assert_eq after-enabled disabled "$(is_enabled)"
  assert_unit_unchanged
  assert_candidate_installed
  assert_settings_unchanged
  snapshot "$CASE_DIR/state.after-install.txt"
  systemctl start dnsmasq-webui.service
  wait_http_ready || fail "disabled candidate did not start manually"
  wait_dns
  assert_eq manual-active active "$(is_active)"
  assert_eq manual-enabled disabled "$(is_enabled)"
  collect_case_logs
}

case_custom_account() {
  log "case custom-account: receipt handshake is chowned to the unit account"
  baseline active custom
  assert_eq before-user "$CUSTOM_USER" "$(process_user)"
  add_receipt_observer
  remove_managed_overlay
  run_installer 30 --system --service --version v0.0.11 \
    --set 'Application__ApplicationTitle=Updated system candidate'
  assert_eq after-active active "$(is_active)"
  assert_eq after-enabled enabled "$(is_enabled)"
  assert_unit_unchanged
  assert_candidate_installed
  assert_settings_unchanged
  assert_contains env-custom 'CustomSetting="retain me"' "$ENV_FILE"
  wait_http_ready || fail "custom-account candidate did not become healthy"
  wait_dns
  assert_eq after-user "$CUSTOM_USER" "$(process_user)"
  assert_eq candidate-exe "$INSTALL_DIR/DnsmasqWebUI" "$(process_exe)"
  assert_receipt_observation
  collect_case_logs
  assert_not_contains app-journal 'Could not acknowledge installer startup' "$CASE_DIR/journal-app.txt"
}

case_rollback_exit() {
  log "case rollback-exit: candidate exits before receipt; old binary/state restored"
  baseline active root
  remove_managed_overlay
  if run_installer 20 --system --service --version v0.0.11 \
    --set 'Dnsmasq__MainConfigPath=/nonexistent/dnsmasq-main.conf'; then
    fail "candidate with a missing main config unexpectedly succeeded"
  fi
  assert_previous_restored
  assert_eq after-active active "$(is_active)"
  assert_eq after-enabled enabled "$(is_enabled)"
  assert_unit_unchanged
  wait_http_root
  wait_dns
  failed=$(find /opt -maxdepth 1 -type d -name '.dnsmasq-webui-failed.*' | head -n1)
  [ -n "$failed" ] || fail "failed candidate was not retained"
  [ -x "$failed/candidate/DnsmasqWebUI" ] || fail "failed candidate binary missing"
  assert_eq failed-candidate-sha "$CANDIDATE_BINARY_SHA" "$(hash_file "$failed/candidate/DnsmasqWebUI")"
  assert_eq startup-probe absent "$([ -e "$INSTALL_DIR/$STARTUP_DIR" ] && echo present || echo absent)"
  collect_case_logs
}

case_rollback_missing_receipt() {
  log "case rollback-missing-receipt: active candidate without receipt is rejected"
  baseline active root
  remove_managed_overlay
  DROPIN=/etc/systemd/system/dnsmasq-webui.service.d/protect-system.conf
  mkdir -p "$(dirname "$DROPIN")"
  cat > "$DROPIN" <<EOF
[Service]
ProtectSystem=strict
ReadWritePaths=$CONF_DIR /var/log /run /tmp /root
EOF
  chmod 0644 "$DROPIN"
  systemctl daemon-reload
  DROPIN_SHA_BEFORE=$(hash_file "$DROPIN")
  if run_installer 5 --system --service --version v0.0.11 \
    --set 'Application__ApplicationTitle=Updated system candidate'; then
    fail "candidate with an unwritable receipt unexpectedly succeeded"
  fi
  assert_contains installer-timeout 'did not confirm startup within' "$CASE_DIR/installer.log"
  assert_previous_restored
  assert_eq after-active active "$(is_active)"
  assert_eq after-enabled enabled "$(is_enabled)"
  assert_unit_unchanged
  wait_http_root
  wait_dns
  failed=$(find /opt -maxdepth 1 -type d -name '.dnsmasq-webui-failed.*' | head -n1)
  [ -n "$failed" ] || fail "failed candidate was not retained"
  assert_eq failed-candidate-sha "$CANDIDATE_BINARY_SHA" "$(hash_file "$failed/candidate/DnsmasqWebUI")"
  collect_case_logs
}

case_rollback_stale_receipt() {
  log "case rollback-stale-receipt: stale token/PID receipt is rejected"
  baseline active custom
  remove_managed_overlay
  DROPIN=/etc/systemd/system/dnsmasq-webui.service.d/stale-receipt.conf
  mkdir -p "$(dirname "$DROPIN")"
  cat > "$DROPIN" <<EOF
[Service]
ProtectSystem=strict
ReadWritePaths=$CONF_DIR /var/log /run /tmp $INSTALL_DIR /var/lib/dnsmasq-webui-svc /var/lib/sudo
ExecStartPre=+/usr/local/sbin/write-stale-receipt
EOF
  chmod 0644 "$DROPIN"
  systemctl daemon-reload
  DROPIN_SHA_BEFORE=$(hash_file "$DROPIN")
  if run_installer 5 --system --service --version v0.0.11 \
    --set 'Application__ApplicationTitle=Updated system candidate'; then
    fail "candidate with a stale receipt unexpectedly succeeded"
  fi
  assert_contains installer-timeout 'did not confirm startup within' "$CASE_DIR/installer.log"
  assert_previous_restored
  assert_eq after-active active "$(is_active)"
  assert_eq after-enabled enabled "$(is_enabled)"
  assert_eq after-user "$CUSTOM_USER" "$(process_user)"
  assert_unit_unchanged
  wait_http_root
  wait_dns
  failed=$(find /opt -maxdepth 1 -type d -name '.dnsmasq-webui-failed.*' | head -n1)
  [ -n "$failed" ] || fail "failed candidate was not retained"
  assert_eq failed-candidate-sha "$CANDIDATE_BINARY_SHA" "$(hash_file "$failed/candidate/DnsmasqWebUI")"
  collect_case_logs
}

case_rollback_timeout() {
  log "case rollback-timeout: active but slow startup is not accepted without receipt"
  baseline active root
  remove_managed_overlay
  if run_installer 3 --system --service --version v0.0.11 \
    --set 'Dnsmasq__RestartCommand=/usr/local/sbin/slow-restart-dnsmasq-fixture' \
    --set 'Application__ApplicationTitle=Updated system candidate'; then
    fail "candidate with slow startup unexpectedly succeeded"
  fi
  assert_contains installer-timeout 'did not confirm startup within' "$CASE_DIR/installer.log"
  assert_previous_restored
  assert_eq after-active active "$(is_active)"
  assert_eq after-enabled enabled "$(is_enabled)"
  assert_unit_unchanged
  wait_http_root
  wait_dns
  failed=$(find /opt -maxdepth 1 -type d -name '.dnsmasq-webui-failed.*' | head -n1)
  [ -n "$failed" ] || fail "failed candidate was not retained"
  assert_eq failed-candidate-sha "$CANDIDATE_BINARY_SHA" "$(hash_file "$failed/candidate/DnsmasqWebUI")"
  collect_case_logs
}

run_case() {
  name=$1
  func=$2
  CASE_DIR="$EVIDENCE_DIR/cases/$name"
  mkdir -p "$CASE_DIR"
  chmod 0755 "$CASE_DIR"
  : > "$CASE_DIR/assertions.txt"
  log "=== case $name ==="
  # Run the case in a subshell with errexit enabled. The parent must not use
  # this subshell as an if/while condition: POSIX shells suppress errexit for
  # the whole condition context, which would let a failed installer or
  # assertion continue and turn a false pass into a hung wait. Disable errexit
  # only in the parent while capturing the subshell status, then restore it.
  set +e
  (
    trap - 0
    set -eu
    "$func"
  )
  status=$?
  set -e
  collect_case_logs || true
  if [ "$status" -eq 0 ]; then
    printf 'PASS %s\n' "$name" >> "$EVIDENCE_DIR/SUMMARY.txt"
  else
    printf 'FAIL %s (status %s)\n' "$name" "$status" >> "$EVIDENCE_DIR/SUMMARY.txt"
    CASE_FAILED=1
  fi
}

# Environment record for the evidence directory.
{
  printf 'date=%s\n' "$(date -u '+%Y-%m-%dT%H:%M:%SZ')"
  printf 'uname=%s\n' "$(uname -a)"
  printf 'os_release=%s\n' "$(tr '\n' ' ' < /etc/os-release)"
  printf 'systemd=%s\n' "$(systemctl --version | head -n1)"
  printf 'dnsmasq=%s\n' "$(dnsmasq --version | head -n1)"
  printf 'virt=%s\n' "$(systemd-detect-virt 2>/dev/null || true)"
  printf 'candidate_zip=%s\n' "$CANDIDATE_ZIP"
  printf 'candidate_zip_sha=%s\n' "$(hash_file "$CANDIDATE_ZIP")"
  printf 'previous_zip=%s\n' "$PREVIOUS_ZIP"
  printf 'previous_zip_sha=%s\n' "$(hash_file "$PREVIOUS_ZIP")"
  printf 'installer_sha=%s\n' "$(hash_file "$REPO_DIR/scripts/install.sh")"
  printf 'cases=%s\n' "$CASES"
} > "$EVIDENCE_DIR/environment.txt"

extract_archives
install_fixture_services
prepare_release_fixture

{
  printf 'candidate_version=%s\n' "$CANDIDATE_VERSION"
  printf 'candidate_binary_sha=%s\n' "$CANDIDATE_BINARY_SHA"
  printf 'previous_version=not-probed (v0.0.10 has no safe --version)\n'
  printf 'previous_binary_sha=%s\n' "$PREVIOUS_BINARY_SHA"
  printf 'dnsmasq_version=%s\n' "$(dnsmasq --version | head -n1)"
} >> "$EVIDENCE_DIR/environment.txt"

for case_name in $CASES; do
  case "$case_name" in
    active-enabled) run_case "$case_name" case_active_enabled ;;
    inactive-enabled) run_case "$case_name" case_inactive_enabled ;;
    inactive-disabled) run_case "$case_name" case_inactive_disabled ;;
    custom-account) run_case "$case_name" case_custom_account ;;
    rollback-exit) run_case "$case_name" case_rollback_exit ;;
    rollback-missing-receipt) run_case "$case_name" case_rollback_missing_receipt ;;
    rollback-stale-receipt) run_case "$case_name" case_rollback_stale_receipt ;;
    rollback-timeout) run_case "$case_name" case_rollback_timeout ;;
    *) fail "unknown case: $case_name" ;;
  esac
done

if [ -f "$WORK_DIR/release-fixture.log" ]; then
  cp "$WORK_DIR/release-fixture.log" "$EVIDENCE_DIR/release-fixture.log" 2>/dev/null || true
fi
cat "$EVIDENCE_DIR/SUMMARY.txt"
[ "$CASE_FAILED" -eq 0 ] || exit 1
printf 'all systemd installer acceptance cases passed\n'
