#!/usr/bin/env sh
# Stage real helper operations around a tiny mock candidate, without systemd/DNS.
set -eu
SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
TEST_DIR=$(mktemp -d)
trap 'rm -rf "$TEST_DIR"' 0
trap 'exit 1' HUP INT TERM
TEST_SHELL_BIN=${TEST_SHELL_BIN:-${TEST_SHELL:-sh}}
TEST_SHELL_ARG=${TEST_SHELL_ARG:-}

run_test_shell() {
  if [ -n "$TEST_SHELL_ARG" ]; then
    "$TEST_SHELL_BIN" "$TEST_SHELL_ARG" "$@"
  else
    "$TEST_SHELL_BIN" "$@"
  fi
}

sed '/^# Parse args$/,$d' "$SCRIPT_DIR/install.sh" > "$TEST_DIR/helpers.sh"
cat > "$TEST_DIR/run-case.sh" <<'CASE'
#!/usr/bin/env sh
set -eu
. "$1"
INSTALL_DIR="$2/install"
mode=$3
mkdir -p "$INSTALL_DIR"
printf 'custom settings\n' > "$INSTALL_DIR/appsettings.json"
printf 'runtime overrides\n' > "$INSTALL_DIR/appsettings.Overrides.json"
printf 'old binary\n' > "$INSTALL_DIR/obsolete.dll"
printf 'old app binary\n' > "$INSTALL_DIR/DnsmasqWebUI"
printf '{}\n' > "$INSTALL_DIR/DnsmasqWebUI.deps.json"
printf '{}\n' > "$INSTALL_DIR/DnsmasqWebUI.runtimeconfig.json"
chmod 755 "$INSTALL_DIR/DnsmasqWebUI"
printf 'ASPNETCORE_URLS="http://127.0.0.1:9191"\n' > "$INSTALL_DIR/dnsmasq-webui.env"
CONFIG_VARS_FILE=$(mktemp)
printf 'Application__ApplicationTitle=Updated title\n' > "$CONFIG_VARS_FILE"
DNSMASQ_INSTALL_STARTUP_TIMEOUT_SECONDS=2
export DNSMASQ_INSTALL_STARTUP_TIMEOUT_SECONDS
# Make timeout cases deterministic without delaying the suite.
sleep() { :; }
# Mock every systemd interaction, including a pre-existing active disabled unit.
systemctl_for_install() {
  case "$1" in
    show)
      case "$4" in
        WorkingDirectory) printf '%s\n' "$INSTALL_DIR" ;;
        MainPID) printf '2345\n' ;;
        User) id -u ;;
        Group) id -g ;;
        *) return 1 ;;
      esac ;;
    is-active)
      [ "$mode" != inactive ] || return 3
      if [ "$mode" = late-failure ] && [ -e "$CASE_DIR/start-attempted" ]; then return 3; fi
      return 0 ;;
    stop|start)
      printf '%s\n' "$1" >> "$CASE_DIR/service-calls"
      if [ "$1" = start ] && [ "$mode" = restart-failure ] && [ ! -e "$CASE_DIR/start-failed" ]; then
        : > "$CASE_DIR/start-failed"
        return 9
      fi
      if [ "$1" = start ]; then
        : > "$CASE_DIR/start-attempted"
        if [ -f "$INSTALL_DIR/.dnsmasq-webui-startup/token" ]; then
          token=$(cat "$INSTALL_DIR/.dnsmasq-webui-startup/token")
          case "$mode" in
            startup-timeout|late-failure) ;;
            stale-marker) printf 'previous-token 2345\n' > "$INSTALL_DIR/.dnsmasq-webui-startup/ready" ;;
            wrong-pid) printf '%s 9999\n' "$token" > "$INSTALL_DIR/.dnsmasq-webui-startup/ready" ;;
            *) printf '%s 2345\n' "$token" > "$INSTALL_DIR/.dnsmasq-webui-startup/ready" ;;
          esac
        fi
      fi
      ;;
    *) printf 'unexpected systemctl operation: %s\n' "$*" >&2; return 1 ;;
  esac
}
CASE_DIR=$2
# Never touch the invoking user's real ~/.local/bin during helper tests.
link_install_command() { : > "$CASE_DIR/link-created"; }
prepare_install_stage
printf 'dnsmasq-webui --version v1\n' > "$STAGE_DIR/installer-preflight"
printf 'bundled defaults\n' > "$STAGE_DIR/appsettings.json"
cat > "$STAGE_DIR/DnsmasqWebUI" <<'APP'
#!/bin/sh
[ "$#" = 1 ] && [ "$1" = --version ] || exit 42
printf 'dnsmasq-webui 0.0.11\n'
APP
chmod 755 "$STAGE_DIR/DnsmasqWebUI"
case "$mode" in
  bad-runtime) printf '#!/bin/sh\nexit 7\n' > "$STAGE_DIR/DnsmasqWebUI" ;;
  old-release) rm "$STAGE_DIR/installer-preflight" ;;
esac
activate_install_stage
if [ "$mode" = rollback ]; then exit 23; fi
install_systemd_unit "$INSTALL_DIR"
finish_install
[ "$(cat "$INSTALL_DIR/appsettings.json")" = 'custom settings' ]
[ "$(cat "$INSTALL_DIR/appsettings.Overrides.json")" = 'runtime overrides' ]
[ "$(cat "$INSTALL_DIR/bundled-defaults/appsettings.json")" = 'bundled defaults' ]
[ ! -e "$INSTALL_DIR/.dnsmasq-webui-startup" ]
[ ! -e "$INSTALL_DIR/obsolete.dll" ]
[ -f "$BACKUP_DIR/previous/obsolete.dll" ]
grep -Fqx 'Application__ApplicationTitle="Updated title"' "$INSTALL_DIR/dnsmasq-webui.env"
CASE

for mode in success inactive bad-runtime old-release rollback restart-failure late-failure startup-timeout stale-marker wrong-pid; do
  case_dir="$TEST_DIR/$mode"
  mkdir "$case_dir"
  if run_test_shell "$TEST_DIR/run-case.sh" "$TEST_DIR/helpers.sh" "$case_dir" "$mode"; then
    case "$mode" in success|inactive) ;; *) printf 'FAIL: %s unexpectedly succeeded\n' "$mode" >&2; exit 1 ;; esac
  else
    case "$mode" in success|inactive) printf 'FAIL: staged upgrade failed\n' >&2; exit 1 ;; esac
    [ -f "$case_dir/install/obsolete.dll" ] || { printf 'FAIL: original install lost\n' >&2; exit 1; }
    [ "$(cat "$case_dir/install/appsettings.json")" = 'custom settings' ]
  fi
  if [ "$mode" = success ] || [ "$mode" = inactive ]; then
    [ -f "$case_dir/link-created" ]
  else
    [ ! -e "$case_dir/link-created" ] || { printf 'FAIL: failed install changed command link\n' >&2; exit 1; }
  fi
  if [ "$mode" = bad-runtime ] || [ "$mode" = old-release ] || [ "$mode" = inactive ]; then
    [ ! -e "$case_dir/service-calls" ] || { printf 'FAIL: preflight stopped service\n' >&2; exit 1; }
  elif [ "$mode" = restart-failure ] || [ "$mode" = late-failure ] || [ "$mode" = startup-timeout ] || [ "$mode" = stale-marker ] || [ "$mode" = wrong-pid ]; then
    [ "$(cat "$case_dir/service-calls")" = "$(printf 'stop\nstart\nstop\nstart')" ] || {
      printf 'FAIL: failed start did not restore prior service\n' >&2; exit 1;
    }
  else
    [ "$(cat "$case_dir/service-calls")" = "$(printf 'stop\nstart')" ] || {
      printf 'FAIL: service running state not preserved\n' >&2; exit 1;
    }
  fi
done
printf 'staged installation checks passed\n'
