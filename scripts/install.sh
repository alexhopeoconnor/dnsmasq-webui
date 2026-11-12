#!/usr/bin/env sh
# Download and install dnsmasq-webui from a GitHub release. Picks the binary
# matching the current OS/arch (RID). Run from a clone or via:
#   curl -sSL https://raw.githubusercontent.com/alexhopeoconnor/dnsmasq-webui/master/scripts/install.sh | sh
set -e

GITHUB_REPO="alexhopeoconnor/dnsmasq-webui"
# Host installs are intentionally local-only. Container images set their own
# all-interface binding because the container network is the intended boundary.
DEFAULT_ASPNETCORE_URLS="ASPNETCORE_URLS=http://127.0.0.1:8080"

RELEASE_TAG=""
LIST=false
INSTALL_DIR=""
SYSTEM_INSTALL=false
SERVICE=false
UNINSTALL=false
PURGE=false
UPDATE=false
BUILD_FROM_SOURCE=false
INSTALLER_REPOSITORY_DIR=""

# When run from a checkout, protect that checkout even if the caller's current
# directory is elsewhere. A curl | sh invocation has no repository to infer.
case "$0" in
  */*)
    INSTALLER_SCRIPT_DIR=$(cd "$(dirname "$0")" 2>/dev/null && pwd -P) || INSTALLER_SCRIPT_DIR=""
    if [ -n "$INSTALLER_SCRIPT_DIR" ] && [ -d "$INSTALLER_SCRIPT_DIR/../.git" ]; then
      INSTALLER_REPOSITORY_DIR=$(cd "$INSTALLER_SCRIPT_DIR/.." && pwd -P)
    fi
    ;;
esac

# Config to apply at install: env vars DNSMASQ_WEBUI_* and --set KEY=VALUE.
# CONFIG_SET_FILE: --set args appended during parse. CONFIG_VARS_FILE: built after parse (env first, then --set).
CONFIG_SET_FILE=""
CONFIG_VARS_FILE=""
# Create temp files for config; we'll create CONFIG_VARS_FILE after parsing.
CONFIG_SET_FILE="$(mktemp)"
STAGE_DIR=""
LOCK_DIR=""
BACKUP_DIR=""
DOWNLOAD_ZIP=""
ENV_BACKUP=""
ENV_ROLLBACK_PATH=""
ENV_EXISTED=false
STAGED_ENV_UPDATED=false
NEW_UNIT_PATH=""
SERVICE_RESTART_ATTEMPTED=false
INSTALL_ACTIVATED=false
INSTALL_COMPLETE=false
SERVICE_EXISTS=false
SERVICE_WAS_ACTIVE=false
SERVICE_STOPPED=false
STARTUP_TOKEN=""
trap cleanup_install 0
trap 'exit 1' HUP INT TERM

# Default install dir (user-writable, no sudo). Overridden by --dir or --system.
default_install_dir() {
  if [ -z "${HOME:-}" ]; then
    echo "Error: HOME must be set for the default install directory." >&2
    return 1
  fi
  echo "${HOME}/.local/share/dnsmasq-webui"
}

usage() {
  echo "Usage: $0 [OPTIONS]"
  echo ""
  echo "Download and install dnsmasq-webui from a GitHub release for this machine's OS/arch."
  echo "Supports install, update, and switch-release (re-run with same --dir and different --version)."
  echo ""
  echo "Release:"
  echo "  --list             List available releases (tag, name, published_at) and exit."
  echo "  --version TAG      Install release TAG (v0.0.11 or newer). Default: latest."
  echo "  --update           Install latest into the selected --dir/--system target (default: user directory)."
  echo "  --build-from-source  Build from source instead of downloading (requires .NET SDK and a git clone; not supported when run via curl | sh). Auto-detects RID for your machine. Use if the prebuilt binary fails to start (e.g. TypeLoadException)."
  echo "  -h, -?, --help     Show this help."
  echo ""
  echo "Install location:"
  echo "  (default)         Install to ~/.local/share/dnsmasq-webui; create ~/.local/bin/dnsmasq-webui symlink if possible."
  echo "  --dir DIR          Install into DIR instead."
  echo "  --system           Install to /opt/dnsmasq-webui and symlink /usr/local/bin/dnsmasq-webui. Requires root (run with sudo)."
  echo ""
  echo "Service (systemd):"
  echo "  --service          Install a systemd unit so the app can run as a service (start on boot)."
  echo "                     With --system: installs system unit (requires root). Without: installs user unit (no sudo)."
  echo "                     Existing units retain their enabled/active state. Remove another installation explicitly before switching."
  echo "                     Only supported on systemd-based systems; errors if systemd is not available."
  echo "                     New services listen only on 127.0.0.1:8080 unless ASPNETCORE_URLS is set explicitly."
  echo ""
  echo "Config (applied at install for service or written to install dir for manual run):"
  echo "  --set KEY=VALUE    Set an env var for the app (e.g. Application__ApplicationTitle=Tree DNS, ASPNETCORE_URLS=http://127.0.0.1:8080)."
  echo "                     Multiple --set allowed. With sudo, use --set (env vars are not passed to the script by default)."
  echo "  Env: DNSMASQ_WEBUI_*  Any env var starting with DNSMASQ_WEBUI_ is passed through (e.g. DNSMASQ_WEBUI_Application__ApplicationTitle=Tree DNS)."
  echo "                     For system install with sudo, prefer --set or run with sudo -E to preserve env."
  echo ""
  echo "Uninstall:"
  echo "  --uninstall        Remove symlinks and systemd units (user and, if root, system). Does not remove install directory."
  echo "  --purge            With --uninstall: also remove the install directory (use --dir or --system to specify which)."
  echo "                     E.g. $0 --uninstall --purge   # remove default user dir"
  echo "                     sudo $0 --uninstall --purge --system   # also remove /opt/dnsmasq-webui"
  echo ""
  echo "Examples:"
  echo "  $0                          # Install latest"
  echo "  $0 --update                  # Reinstall latest to default dir (upgrade)"
  echo "  $0 --version v1.0.0         # Install v1.0.0 to default dir"
  echo "  $0 --dir /opt/dnsmasq-webui  # Install to custom dir"
  echo "  sudo $0 --system             # System-wide install to /opt, runnable as dnsmasq-webui"
  echo "  $0 --service                 # Install + user systemd service (starts when you log in)"
  echo "  sudo $0 --system --service   # Install + system systemd service (starts at boot)"
  echo "  sudo $0 --system --service --set Application__ApplicationTitle=Tree\ DNS"
  echo "  sudo $0 --system --service --set ASPNETCORE_URLS=http://0.0.0.0:8080  # deliberately expose on the network"
  echo "  $0 --uninstall               # Remove services and symlinks only"
  echo "  $0 --uninstall --purge       # Remove services, symlinks, and default install dir"
  echo "  sudo $0 --uninstall --purge --system   # Also remove /opt/dnsmasq-webui"
  echo "  $0 --list                   # List releases"
  echo "  $0 --build-from-source      # Build locally (if prebuilt binary fails on your system)"
  echo ""
  echo "After install, configure via appsettings.json or Dnsmasq__* env vars (or use --set / DNSMASQ_WEBUI_* at install). If you used --service, enable/start with systemctl. If the app fails to start with TypeLoadException or a glibc error, try --build-from-source (requires .NET SDK)."
  exit 0
}

# Only single-line values are accepted as new settings. Existing EnvironmentFile
# text is preserved verbatim and is never evaluated as shell code.
validate_assignment() {
  case "$1" in
    *=*) ;;
    *) echo "Error: expected KEY=VALUE: $1" >&2; return 1 ;;
  esac
  assignment_key=${1%%=*}
  case "$assignment_key" in
    ''|[!A-Za-z_]*|*[!A-Za-z0-9_]*)
      echo "Error: invalid environment variable name: $assignment_key" >&2; return 1 ;;
  esac
  case "$1" in
    *'
'*|*"$(printf '\r')"*)
      echo "Error: new environment settings must not contain line breaks." >&2; return 1 ;;
  esac
}

# Environment values precede --set, so the final explicit assignment wins.
collect_config() {
  local env_key value
  CONFIG_VARS_FILE="$(mktemp)"
  env | sed -n 's/^\(DNSMASQ_WEBUI_[A-Za-z_][A-Za-z0-9_]*\)=.*/\1/p' | sort -u > "${CONFIG_VARS_FILE}.keys"
  while IFS= read -r env_key; do
    # A sentinel preserves trailing newlines so validation can reject them.
    value="$(printenv "$env_key" && printf '.')" || return 1
    value=${value%.}
    value=${value%?} # printenv's terminating newline
    validate_assignment "${env_key#DNSMASQ_WEBUI_}=$value" || return 1
    printf '%s=%s\n' "${env_key#DNSMASQ_WEBUI_}" "$value" >> "$CONFIG_VARS_FILE"
  done < "${CONFIG_VARS_FILE}.keys"
  rm -f "${CONFIG_VARS_FILE}.keys"
  cat "$CONFIG_SET_FILE" >> "$CONFIG_VARS_FILE"
}

# Keep existing records (including quoted/multiline commands) intact, then append
# explicit overrides. EnvironmentFile uses the last assignment for a key. The
# fallback is prepended, so even an existing explicit empty URL takes precedence.
# Do not source this file: EnvironmentFile syntax is not shell syntax.
write_env_file() (
  path=$1
  default_urls=${2:-}
  [ -s "$CONFIG_VARS_FILE" ] || [ ! -f "$path" ] || exit 0
  [ -s "$CONFIG_VARS_FILE" ] || [ -n "$default_urls" ] || exit 0
  temp_env="$(mktemp "$(dirname "$path")/.dnsmasq-webui-env.XXXXXX")"
  trap 'rm -f "$temp_env"' 0
  trap 'exit 1' HUP INT TERM
  if [ -f "$path" ]; then
    cp -p "$path" "$temp_env"
  fi
  # Assemble separately so cp -p preserves the original mode/owner on temp_env.
  {
    if [ -n "$default_urls" ]; then
      printf '%s\n' "$default_urls"
    fi
    if [ -f "$path" ]; then
      cat "$path"
      printf '\n'
    fi
    while IFS= read -r line || [ -n "$line" ]; do
      [ -n "$line" ] || continue
      validate_assignment "$line" || exit 1
      key=${line%%=*}
      value=${line#*=}
      # systemd leaves $ and backticks literal. Escape only the characters with
      # special meaning inside its double-quoted values.
      value=$(printf '%s' "$value" | sed 's/\\/\\\\/g; s/"/\\"/g')
      printf '%s="%s"\n' "$key" "$value"
    done < "$CONFIG_VARS_FILE"
  } > "$temp_env"
  mv -f "$temp_env" "$path"
)

# Resolve an install target without creating it. Keeping the final component
# separate lets us reject a symlink target before any purge or directory swap.
resolve_install_target() {
  case "$1" in
    /*) _install_candidate="$1" ;;
    *)  _install_candidate="$(pwd -P)/$1" ;;
  esac

  case "/$_install_candidate/" in
    */./*|*/../*)
      echo "Error: install directory must not contain . or .. path segments." >&2
      return 1
      ;;
  esac

  _install_name=$(basename "$_install_candidate")
  case "$_install_name" in ''|/|.|..)
    echo "Error: unsafe install directory: $1" >&2
    return 1
    ;;
  esac
  [ ! -L "$_install_candidate" ] || {
    echo "Error: install directory must not be a symlink: $1" >&2
    return 1
  }

  _install_parent=$(dirname "$_install_candidate")
  _install_tail="$_install_name"
  while [ ! -d "$_install_parent" ]; do
    [ ! -e "$_install_parent" ] || {
      echo "Error: install parent is not a directory: $_install_parent" >&2
      return 1
    }
    [ "$_install_parent" != / ] || return 1
    _install_tail="$(basename "$_install_parent")/$_install_tail"
    _install_parent=$(dirname "$_install_parent")
  done

  _install_parent=$(cd -P "$_install_parent" 2>/dev/null && pwd) || return 1
  printf '%s/%s\n' "$_install_parent" "$_install_tail"
}

is_recognized_install_directory() {
  _known_install_dir=$1
  [ -f "$_known_install_dir/DnsmasqWebUI" ] &&
    [ ! -L "$_known_install_dir/DnsmasqWebUI" ] &&
    [ -f "$_known_install_dir/DnsmasqWebUI.deps.json" ] &&
    [ -f "$_known_install_dir/DnsmasqWebUI.runtimeconfig.json" ]
}

is_empty_install_directory() {
  [ -z "$(find "$1" -mindepth 1 -maxdepth 1 -print -quit)" ]
}

# Validate every destructive or mutating install target. The optional argument
# `create-parent` permits staging a new install; purge callers remain read-only.
validate_install_target() {
  _install_mode=${1:-existing}
  [ -n "$INSTALL_DIR" ] || {
    echo "Error: install directory is required." >&2
    return 1
  }

  _install_resolved=$(resolve_install_target "$INSTALL_DIR") || return 1
  case "$_install_resolved" in
    /|/tmp|/var|/var/tmp|/home|/usr|/etc|/opt)
      echo "Error: refusing broad install directory: $INSTALL_DIR" >&2
      return 1
      ;;
  esac
  # Never accept the root of a conventional Linux home directory as an install
  # target, even when this script happens to run as a different user.
  case "$_install_resolved" in
    /home/*)
      _install_home_tail=${_install_resolved#/home/}
      case "$_install_home_tail" in
        */*) ;;
        *)
          echo "Error: refusing a user home directory as an install target." >&2
          return 1
          ;;
      esac
      ;;
  esac

  _install_cwd=$(pwd -P)
  if [ "$_install_resolved" = "$_install_cwd" ]; then
    echo "Error: refusing the current working directory as an install target." >&2
    return 1
  fi
  if [ -n "$INSTALLER_REPOSITORY_DIR" ] && [ "$_install_resolved" = "$INSTALLER_REPOSITORY_DIR" ]; then
    echo "Error: refusing the source checkout as an install target." >&2
    return 1
  fi

  if [ -n "${HOME:-}" ] && [ -d "${HOME}" ]; then
    _install_home=$(cd -P "${HOME}" 2>/dev/null && pwd) || _install_home=""
    case "$_install_resolved" in
      "$_install_home"|"$_install_home/.local"|"$_install_home/.local/share")
        echo "Error: refusing broad install directory: $INSTALL_DIR" >&2
        return 1
        ;;
    esac
  fi

  _install_parent=$(dirname "$_install_resolved")
  if [ "$_install_mode" = create-parent ] && [ ! -d "$_install_parent" ]; then
    mkdir -p "$_install_parent"
  fi
  [ -d "$_install_parent" ] || {
    echo "Error: install parent directory does not exist: $_install_parent" >&2
    return 1
  }

  _install_parent=$(cd -P "$_install_parent" 2>/dev/null && pwd) || return 1
  INSTALL_DIR="$_install_parent/$(basename "$_install_resolved")"
  [ ! -L "$INSTALL_DIR" ] || {
    echo "Error: install directory must not be a symlink: $INSTALL_DIR" >&2
    return 1
  }
  if [ -e "$INSTALL_DIR" ] && [ ! -d "$INSTALL_DIR" ]; then
    echo "Error: install target is not a directory: $INSTALL_DIR" >&2
    return 1
  fi
  if [ -d "$INSTALL_DIR" ] &&
     ! is_empty_install_directory "$INSTALL_DIR" &&
     ! is_recognized_install_directory "$INSTALL_DIR"; then
    echo "Error: existing install directory is not a recognized dnsmasq-webui installation: $INSTALL_DIR" >&2
    return 1
  fi
}

# Stage in the destination filesystem; no live application files are overwritten.
prepare_install_stage() {
  local parent name
  validate_install_target create-parent || return 1
  name=$(basename "$INSTALL_DIR")
  parent=$(dirname "$INSTALL_DIR")
  if ! mkdir "$parent/.$name.install-lock" 2>/dev/null; then
    echo "Error: installation lock exists: $parent/.$name.install-lock. Finish the other installer, or remove a stale lock after checking no installer is running." >&2
    return 1
  fi
  LOCK_DIR="$parent/.$name.install-lock"
  STAGE_DIR=$(mktemp -d "$parent/.dnsmasq-webui-stage.XXXXXX")
}

systemctl_for_install() {
  if [ "$SYSTEM_INSTALL" = true ]; then
    systemctl "$@"
  else
    systemctl --user "$@"
  fi
}

# Capture only a unit installed at this destination. A different installation's
# unit must not be stopped just because it has the same name.
inspect_install_service() {
  SERVICE_EXISTS=false
  SERVICE_WAS_ACTIVE=false
  if command -v systemctl >/dev/null 2>&1; then
    service_dir=$(systemctl_for_install show dnsmasq-webui.service -p WorkingDirectory --value 2>/dev/null || true)
    if [ "$service_dir" = "$INSTALL_DIR" ]; then
      SERVICE_EXISTS=true
      if systemctl_for_install is-active --quiet dnsmasq-webui.service; then
        SERVICE_WAS_ACTIVE=true
      fi
    elif [ "$SERVICE" = true ] && [ -n "$service_dir" ]; then
      echo "Error: dnsmasq-webui.service belongs to $service_dir; use that install directory or remove the old unit explicitly." >&2
      return 1
    fi
  fi
}

activate_install_stage() {
  # Older binaries have no side-effect-free --version path. Never execute them
  # speculatively; use the matching older installer for those releases.
  if [ ! -f "$STAGE_DIR/installer-preflight" ] ||
     [ "$(cat "$STAGE_DIR/installer-preflight")" != 'dnsmasq-webui --version v1' ]; then
    echo "Error: this installer requires a release with safe --version preflight (v0.0.11 or later). No installation files were changed." >&2
    return 1
  fi
  [ -x "$STAGE_DIR/DnsmasqWebUI" ] || { echo "Error: candidate executable is missing or not executable." >&2; return 1; }
  command -v timeout >/dev/null 2>&1 || { echo "Error: timeout (coreutils) is required for installation preflight." >&2; return 1; }
  candidate_version=$(timeout 15 "$STAGE_DIR/DnsmasqWebUI" --version) || {
    echo "Error: candidate runtime check failed; existing installation retained." >&2; return 1;
  }
  case "$candidate_version" in
    'dnsmasq-webui '*) printf 'Validated candidate: %s\n' "$candidate_version" ;;
    *) echo "Error: unexpected candidate version output." >&2; return 1 ;;
  esac
  inspect_install_service
  if [ "$SERVICE_WAS_ACTIVE" = true ]; then
    systemctl_for_install stop dnsmasq-webui.service
    SERVICE_STOPPED=true
  fi
  # Copy settings after stopping the UI so a late runtime override is preserved.
  # Keep the new release's defaults for comparison before carrying local files
  # forward. A separate directory is never loaded as application configuration.
  mkdir -p "$STAGE_DIR/bundled-defaults"
  for settings in "$STAGE_DIR"/appsettings*.json; do
    [ -f "$settings" ] || continue
    cp -p "$settings" "$STAGE_DIR/bundled-defaults/"
  done
  if [ -d "$INSTALL_DIR" ]; then
    for settings in "$INSTALL_DIR"/appsettings*.json "$INSTALL_DIR"/dnsmasq-webui.env; do
      [ -e "$settings" ] || continue
      cp -p "$settings" "$STAGE_DIR/"
    done
    chmod "$(stat -c %a "$INSTALL_DIR")" "$STAGE_DIR"
    chown "$(stat -c %u:%g "$INSTALL_DIR")" "$STAGE_DIR"
  else
    chmod 755 "$STAGE_DIR"
  fi
  ln -s DnsmasqWebUI "$STAGE_DIR/dnsmasq-webui"
  # User/manual settings live inside the staged tree. System service settings
  # are handled separately, with a rollback copy, when installing the unit.
  if [ "$SYSTEM_INSTALL" != true ] && [ -s "$CONFIG_VARS_FILE" ]; then
    write_env_file "$STAGE_DIR/dnsmasq-webui.env" "$DEFAULT_ASPNETCORE_URLS"
    STAGED_ENV_UPDATED=true
  fi
  if [ -d "$INSTALL_DIR" ]; then
    BACKUP_DIR=$(mktemp -d "$(dirname "$INSTALL_DIR")/.dnsmasq-webui-backup.XXXXXX")
    mv "$INSTALL_DIR" "$BACKUP_DIR/previous"
  fi
  mv "$STAGE_DIR" "$INSTALL_DIR"
  STAGE_DIR=""
  INSTALL_ACTIVATED=true
}

link_install_command() {
  if [ "$SYSTEM_INSTALL" = true ]; then
    ln -sf "$INSTALL_DIR/dnsmasq-webui" /usr/local/bin/dnsmasq-webui 2>/dev/null || true
    echo ""
    echo "Installed to $INSTALL_DIR (system-wide)"
    echo "Run: dnsmasq-webui   (or $INSTALL_DIR/dnsmasq-webui)"
  else
    LOCAL_BIN="${HOME:-}/.local/bin"
    if [ -n "${HOME:-}" ] && [ -d "$(dirname "$LOCAL_BIN")" ]; then
      mkdir -p "$LOCAL_BIN"
      if [ -w "$LOCAL_BIN" ]; then
        ln -sf "$INSTALL_DIR/dnsmasq-webui" "$LOCAL_BIN/dnsmasq-webui" 2>/dev/null && echo "Symlink: $LOCAL_BIN/dnsmasq-webui -> $INSTALL_DIR/dnsmasq-webui" || true
      fi
    fi
    echo ""
    echo "Installed to $INSTALL_DIR"
    echo "Run: $INSTALL_DIR/dnsmasq-webui"
    if [ -f "$LOCAL_BIN/dnsmasq-webui" ] 2>/dev/null; then
      echo "  or: dnsmasq-webui   (if ~/.local/bin is in your PATH)"
    fi
  fi

}

# The application acknowledges this one-time request only after its hosted
# startup completes. Checking systemd's active state alone is insufficient for
# Type=exec units: the executable may still be initializing (or about to fail).
prepare_startup_probe() {
  startup_timeout=${DNSMASQ_INSTALL_STARTUP_TIMEOUT_SECONDS:-30}
  case "$startup_timeout" in
    ''|*[!0-9]*) echo "Error: DNSMASQ_INSTALL_STARTUP_TIMEOUT_SECONDS must be a positive integer." >&2; return 1 ;;
  esac
  [ "$startup_timeout" -gt 0 ] || return 1
  startup_probe_dir="$INSTALL_DIR/.dnsmasq-webui-startup"
  [ ! -e "$startup_probe_dir" ] && [ ! -L "$startup_probe_dir" ] || {
    echo "Error: candidate already contains an installer startup probe." >&2; return 1;
  }
  mkdir -m 700 "$startup_probe_dir"
  startup_request=$(mktemp "$startup_probe_dir/token.XXXXXX")
  STARTUP_TOKEN=$(basename "$startup_request")
  printf '%s\n' "$STARTUP_TOKEN" > "$startup_request"
  chmod 600 "$startup_request"
  mv -f "$startup_request" "$startup_probe_dir/token"
  # Existing customized units may run as a dedicated account. The application
  # needs access only to this private probe directory, not write access to its
  # installed executable directory.
  startup_user=$(systemctl_for_install show dnsmasq-webui.service -p User --value)
  startup_group=$(systemctl_for_install show dnsmasq-webui.service -p Group --value)
  if [ -z "$startup_user" ]; then startup_user=$(id -u); fi
  if [ -z "$startup_group" ]; then startup_group=$(id -g "$startup_user"); fi
  chown "$startup_user:$startup_group" "$startup_probe_dir" "$startup_probe_dir/token"
}

wait_for_install_startup() {
  startup_elapsed=0
  while [ "$startup_elapsed" -lt "$startup_timeout" ]; do
    if ! systemctl_for_install is-active --quiet dnsmasq-webui.service; then
      echo "Error: candidate UI service exited before startup completed." >&2
      return 1
    fi
    startup_pid=$(systemctl_for_install show dnsmasq-webui.service -p MainPID --value)
    case "$startup_pid" in
      ''|0|*[!0-9]*) ;;
      *)
        if [ -f "$startup_probe_dir/ready" ] &&
           [ "$(cat "$startup_probe_dir/ready")" = "$STARTUP_TOKEN $startup_pid" ]; then
          rm -rf "$startup_probe_dir"
          STARTUP_TOKEN=""
          return 0
        fi
        ;;
    esac
    sleep 1
    startup_elapsed=$((startup_elapsed + 1))
  done
  echo "Error: candidate UI service did not confirm startup within ${startup_timeout}s." >&2
  return 1
}

finish_install() {
  if [ "$SERVICE_WAS_ACTIVE" = true ]; then
    prepare_startup_probe
    SERVICE_RESTART_ATTEMPTED=true
    systemctl_for_install start dnsmasq-webui.service
    wait_for_install_startup
    SERVICE_STOPPED=false
  fi
  INSTALL_COMPLETE=true
  link_install_command
  if [ -n "$BACKUP_DIR" ]; then
    printf 'Previous installation retained at: %s/previous\n' "$BACKUP_DIR"
  fi
}

cleanup_install() {
  result=$?
  trap - 0
  set +e
  if [ "$INSTALL_COMPLETE" != true ]; then
    if [ "$SERVICE_RESTART_ATTEMPTED" = true ]; then
      systemctl_for_install stop dnsmasq-webui.service
    fi
    if [ "$NEW_UNIT_PATH" != "" ]; then
      systemctl_for_install disable dnsmasq-webui.service
      rm -f "$NEW_UNIT_PATH"
      systemctl_for_install daemon-reload
    fi
    if [ "$INSTALL_ACTIVATED" = true ]; then
      rm -rf "$INSTALL_DIR/.dnsmasq-webui-startup"
      # Keep the failed candidate for diagnosis instead of deleting user files.
      failed_dir=$(mktemp -d "$(dirname "$INSTALL_DIR")/.dnsmasq-webui-failed.XXXXXX")
      mv "$INSTALL_DIR" "$failed_dir/candidate"
      printf 'Failed candidate retained at: %s/candidate\n' "$failed_dir" >&2
    fi
    if [ -n "$BACKUP_DIR" ] && [ -d "$BACKUP_DIR/previous" ] && [ ! -e "$INSTALL_DIR" ]; then
      mv "$BACKUP_DIR/previous" "$INSTALL_DIR"
      rmdir "$BACKUP_DIR"
    fi
    if [ -n "$ENV_ROLLBACK_PATH" ]; then
      if [ "$ENV_EXISTED" = true ]; then
        cp -p "$ENV_BACKUP" "$ENV_ROLLBACK_PATH"
      else
        rm -f "$ENV_ROLLBACK_PATH"
      fi
    fi
    if [ "$SERVICE_STOPPED" = true ]; then
      systemctl_for_install start dnsmasq-webui.service || printf 'Error: could not restart the previous UI service.\n' >&2
    fi
  fi
  [ -z "$STAGE_DIR" ] || rm -rf "$STAGE_DIR"
  [ -z "$LOCK_DIR" ] || rmdir "$LOCK_DIR"
  [ -z "$CONFIG_VARS_FILE" ] || rm -f "${CONFIG_VARS_FILE}.keys"
  rm -f "$CONFIG_SET_FILE" "$CONFIG_VARS_FILE" "$DOWNLOAD_ZIP" "$ENV_BACKUP"
  exit "$result"
}

# Require jq for parsing GitHub API JSON.
check_jq() {
  if command -v jq >/dev/null 2>&1; then
    return
  fi
  echo "Error: jq is required to parse GitHub API responses. Install jq (e.g. apt install jq)." >&2
  exit 1
}

# Safely run jq on release JSON (avoids echo mangling). $1 = JSON, $2+ = jq args.
jq_release() {
  local json
  json="$1"
  shift
  printf '%s' "$json" | jq -r "$@"
}

# Detect RID (same logic as publish-self-contained.sh).
detect_arch() {
  case "$(uname -m)" in
    x86_64|amd64) echo "x64" ;;
    aarch64|arm64) echo "arm64" ;;
    armv7l|armhf) echo "arm32" ;;
    *) echo "x64" ;;
  esac
}

# Map to portable RIDs only (linux-x64, linux-arm64, linux-musl-*). Ubuntu and other
# glibc distros use linux-x64/linux-arm64; Alpine uses linux-musl-*. Used for downloading
# release assets (CI builds portable RIDs only).
detect_rid() {
  local arch
  arch="$(detect_arch)"
  if [ -f /etc/os-release ]; then
    . /etc/os-release
    case "${ID:-}" in
      alpine)
        case "$arch" in
          x64) echo "linux-musl-x64"; return ;;
          arm64) echo "linux-musl-arm64"; return ;;
          *) echo "linux-musl-x64"; return ;;
        esac ;;
    esac
  fi
  case "$arch" in
    arm64) echo "linux-arm64" ;;
    arm32)
      echo "Error: 32-bit ARM is not a supported release platform. Use a 64-bit OS/image (linux-arm64)." >&2
      return 1
      ;;
    *) echo "linux-x64" ;;
  esac
}

# Print detected environment (OS, arch) for user feedback.
print_env_detection() {
  local rid
  rid="$1"
  if [ -f /etc/os-release ]; then
    . /etc/os-release
    echo "Detected: ${ID:-unknown} ${VERSION_ID:-}, $(uname -m) -> RID $rid"
  else
    echo "Detected: $(uname -m) -> RID $rid"
  fi
}

# GET release (latest or by tag). Output raw JSON to stdout.
# Use </dev/null so curl does not consume stdin (script when run via curl | sh).
fetch_release() {
  local api_url
  if [ -z "$RELEASE_TAG" ] || [ "$RELEASE_TAG" = "latest" ]; then
    api_url="https://api.github.com/repos/$GITHUB_REPO/releases/latest"
  else
    api_url="https://api.github.com/repos/$GITHUB_REPO/releases/tags/$RELEASE_TAG"
  fi
  resp="$(curl -sSL -A "dnsmasq-webui-install/1.0" -w "\n%{http_code}" "$api_url" </dev/null)"
  code="$(printf '%s' "$resp" | tail -n1)"
  body="$(printf '%s' "$resp" | sed '$d')"
  if [ "$code" != "200" ]; then
    echo "Error: GitHub API returned $code for $api_url" >&2
    body="$(printf '%s' "$body" | tr -d '\000-\011\013\014\016-\037')"
    printf '%s' "$body" | jq -r '.message // .' 2>/dev/null || printf '%s' "$body" >&2
    exit 1
  fi
  # GitHub API can return release body with unescaped control chars; jq rejects them. Strip control chars (keep \n \r).
  body="$(printf '%s' "$body" | tr -d '\000-\011\013\014\016-\037')"
  printf '%s' "$body"
}

# List releases and exit.
list_releases() {
  check_jq
  api_url="https://api.github.com/repos/$GITHUB_REPO/releases?per_page=20"
  resp="$(curl -sSL -A "dnsmasq-webui-install/1.0" -w "\n%{http_code}" "$api_url" </dev/null)"
  code="$(printf '%s' "$resp" | tail -n1)"
  body="$(printf '%s' "$resp" | sed '$d')"
  if [ "$code" != "200" ]; then
    echo "Error: GitHub API returned $code" >&2
    exit 1
  fi
  body="$(printf '%s' "$body" | tr -d '\000-\011\013\014\016-\037')"
  printf '%s' "$body" | jq -r '.[] | "\(.tag_name)  \(.name)  \(.published_at // .created_at)"'
  exit 0
}

# Find asset download URL whose name contains the given RID. Output trimmed single line or empty.
find_asset_url() {
  local release_json rid raw
  release_json="$1"
  rid="$2"
  raw="$(jq_release "$release_json" --arg rid "$rid" '
    .assets[] | select(.name == ("dnsmasq-webui-" + $rid + ".zip")) | .browser_download_url
  ' | head -n1)"
  # Trim CR and leading/trailing whitespace (defensive for API quirks)
  printf '%s' "$raw" | tr -d '\r' | sed 's/^[[:space:]]*//; s/[[:space:]]*$//'
}

# Remove user systemd unit (stop, disable, rm file). No root. Safe if not present.
remove_user_service() {
  if ! command -v systemctl >/dev/null 2>&1; then
    return 0
  fi
  systemctl --user stop dnsmasq-webui.service 2>/dev/null || true
  systemctl --user disable dnsmasq-webui.service 2>/dev/null || true
  rm -f "${HOME:-}/.config/systemd/user/dnsmasq-webui.service" 2>/dev/null || true
  systemctl --user daemon-reload 2>/dev/null || true
}

# Remove system systemd unit (stop, disable, rm file). Requires root. Safe if not present.
remove_system_service() {
  if [ "$(id -u)" -ne 0 ]; then
    return 0
  fi
  if ! command -v systemctl >/dev/null 2>&1; then
    return 0
  fi
  systemctl stop dnsmasq-webui.service 2>/dev/null || true
  systemctl disable dnsmasq-webui.service 2>/dev/null || true
  rm -f /etc/systemd/system/dnsmasq-webui.service 2>/dev/null || true
  systemctl daemon-reload 2>/dev/null || true
}

# Remove user service for a specific user (by name). Call as root with SUDO_USER.
# Used when installing system service so the invoking user doesn't keep a user unit.
remove_user_service_for() {
  local u
  u="$1"
  [ -n "$u" ] || return 0
  if [ "$(id -u)" -ne 0 ]; then
    return 0
  fi
  # Run as that user to stop/disable and remove their user unit
  su "$u" -c 'systemctl --user stop dnsmasq-webui.service 2>/dev/null; systemctl --user disable dnsmasq-webui.service 2>/dev/null; rm -f ~/.config/systemd/user/dnsmasq-webui.service; systemctl --user daemon-reload 2>/dev/null' 2>/dev/null || true
}

# Uninstall: remove services, symlinks, optionally purge install dir(s).
resolve_uninstall_target() {
  if [ "$SYSTEM_INSTALL" = true ]; then
    INSTALL_DIR="/opt/dnsmasq-webui"
  elif [ -z "$INSTALL_DIR" ]; then
    INSTALL_DIR="$(default_install_dir)"
  fi
  validate_install_target existing
}

do_uninstall() {
  echo "Uninstalling dnsmasq-webui..."
  # Remove user service (current user)
  remove_user_service
  # Remove system service (if root)
  remove_system_service
  # Remove symlinks
  if [ -n "${HOME:-}" ] && [ -L "${HOME}/.local/bin/dnsmasq-webui" ]; then
    rm -f "${HOME}/.local/bin/dnsmasq-webui"
    echo "Removed symlink ~/.local/bin/dnsmasq-webui"
  fi
  if [ "$(id -u)" -eq 0 ] && [ -L /usr/local/bin/dnsmasq-webui ]; then
    rm -f /usr/local/bin/dnsmasq-webui
    echo "Removed symlink /usr/local/bin/dnsmasq-webui"
  fi
  if [ "$PURGE" = true ]; then
    if [ -d "$INSTALL_DIR" ]; then
      if ! is_recognized_install_directory "$INSTALL_DIR"; then
        echo "Error: refusing to purge a directory that is not a recognized dnsmasq-webui installation: $INSTALL_DIR" >&2
        exit 1
      fi
      rm -rf "$INSTALL_DIR"
      echo "Removed directory $INSTALL_DIR"
    else
      echo "Directory $INSTALL_DIR not found."
    fi
  else
    echo "Services and symlinks removed. To also remove the install directory, run with --purge (and --dir or --system if needed)."
  fi
  echo "Uninstall complete."
  exit 0
}

# Build from source and install to INSTALL_DIR. Requires .NET SDK and running from a git clone.
do_install_from_source() {
  local script_dir repo_root publish_output rid publish_dir
  script_dir="$(cd "$(dirname "$0")" && pwd)"
  repo_root="$(cd "$script_dir/.." && pwd)"

  if [ ! -f "$repo_root/scripts/publish-self-contained.sh" ]; then
    echo "Error: --build-from-source requires a git clone (run from the repo directory). Not found: $repo_root/scripts/publish-self-contained.sh" >&2
    echo "Do not use --build-from-source when installing via 'curl ... | sh'; clone the repo first, then run ./scripts/install.sh --build-from-source" >&2
    exit 1
  fi
  if ! command -v dotnet >/dev/null 2>&1; then
    echo "Error: --build-from-source requires the .NET SDK. Install from https://dotnet.microsoft.com/download or your distro (e.g. apt install dotnet-sdk-10.0)." >&2
    exit 1
  fi

  if [ "$SYSTEM_INSTALL" = true ]; then
    if [ "$(id -u)" -ne 0 ]; then
      echo "Error: --system installs to /opt and requires root. Run with sudo: sudo $0 --system --build-from-source" >&2
      exit 1
    fi
    INSTALL_DIR="/opt/dnsmasq-webui"
  elif [ -z "$INSTALL_DIR" ]; then
    INSTALL_DIR="$(default_install_dir)"
  fi

  echo "Building from source (auto-detecting RID for your machine)..."
  publish_output="$(cd "$repo_root" && ./scripts/publish-self-contained.sh 2>&1)" || {
    build_result=$?
    printf '%s\n' "$publish_output" >&2
    return "$build_result"
  }
  echo "$publish_output"
  rid="$(echo "$publish_output" | sed -n 's/^Detected RID: \([^ ]*\).*/\1/p')"
  if [ -z "$rid" ]; then
    rid="$(echo "$publish_output" | sed -n 's/^Publishing self-contained.* for \([^.]*\)\.\.\./\1/p')"
  fi
  if [ -z "$rid" ]; then
    echo "Error: Could not determine RID from build output." >&2
    exit 1
  fi
  publish_dir="$repo_root/src/DnsmasqWebUI/bin/Release/net10.0/$rid/publish"
  if [ ! -d "$publish_dir" ] || [ ! -f "$publish_dir/DnsmasqWebUI" ]; then
    echo "Error: Build output not found at $publish_dir" >&2
    exit 1
  fi

  echo "Staging installation for $INSTALL_DIR ..."
  prepare_install_stage
  cp -a "$publish_dir"/. "$STAGE_DIR/"
  activate_install_stage

  if [ "$SERVICE" = true ] || [ "$SERVICE_EXISTS" = true ]; then
    if [ "$SYSTEM_INSTALL" = true ] && [ "$(id -u)" -ne 0 ]; then
      echo "Error: Installing a system service (--service with --system) requires root." >&2
      exit 1
    fi
    if ! command -v systemctl >/dev/null 2>&1; then
      echo "Error: systemd not found. --service is only supported on systemd-based systems." >&2
      exit 1
    fi
    install_systemd_unit "$INSTALL_DIR"
  elif [ -s "$CONFIG_VARS_FILE" ]; then
    # Keep source installs consistent with release installs: configuration for
    # manual runs is persisted in the install directory, with a local-only URL
    # unless the user explicitly chose another address.
    if [ "$SYSTEM_INSTALL" = true ]; then
      write_env_file "$INSTALL_DIR/dnsmasq-webui.env" "$DEFAULT_ASPNETCORE_URLS"
    fi
    echo "Wrote systemd EnvironmentFile: $INSTALL_DIR/dnsmasq-webui.env. For manual runs, use appsettings.json or explicit environment variables; do not source this file."
  fi

  echo "Configure via appsettings.json in that directory or Dnsmasq__* environment variables (e.g. Dnsmasq__MainConfigPath=/etc/dnsmasq.conf)."
  finish_install
}

# Main install: fetch release, find asset for RID, download, extract, optionally symlink.
do_install() {
  if [ "$BUILD_FROM_SOURCE" = true ]; then
    do_install_from_source
    return
  fi

  echo "Installing dnsmasq-webui..."
  check_jq

  if [ "$SYSTEM_INSTALL" = true ]; then
    if [ "$(id -u)" -ne 0 ]; then
      echo "Error: --system installs to /opt and requires root. Run with sudo: sudo $0 --system" >&2
      exit 1
    fi
    INSTALL_DIR="/opt/dnsmasq-webui"
  elif [ -z "$INSTALL_DIR" ]; then
    INSTALL_DIR="$(default_install_dir)"
  fi

  if [ "$SERVICE" = true ]; then
    if [ "$SYSTEM_INSTALL" = true ] && [ "$(id -u)" -ne 0 ]; then
      echo "Error: Installing a system service (--service with --system) requires root. Run with sudo: sudo $0 --system --service" >&2
      exit 1
    fi
    if ! command -v systemctl >/dev/null 2>&1; then
      echo "Error: systemd not found (no systemctl). --service is only supported on systemd-based systems." >&2
      exit 1
    fi
  fi

  rid="$(detect_rid)" || exit 1
  print_env_detection "$rid"
  echo "Fetching release..."
  release_json="$(fetch_release)"
  tag="$(jq_release "$release_json" '.tag_name')"
  echo "Release: $tag"
  url="$(find_asset_url "$release_json" "$rid")"
  if [ -z "$url" ] || [ "$url" = "null" ]; then
    echo "Error: No asset found for RID $rid in release $tag." >&2
    echo "Available assets:" >&2
    jq_release "$release_json" '.assets[].name' | sed 's/^/  /' >&2
    exit 1
  fi

  prepare_install_stage
  DOWNLOAD_ZIP="$(mktemp)"
  echo "Downloading $url ..."
  curl -fsSL -A "dnsmasq-webui-install/1.0" -o "$DOWNLOAD_ZIP" "$url" </dev/null
  unzip -tq "$DOWNLOAD_ZIP" >/dev/null
  # Reject traversal before extraction; release payloads contain ordinary files
  # and directories only. Extract into a fresh stage, never the live install.
  unzip -Z1 "$DOWNLOAD_ZIP" | awk '
    /^\// || /(^|\/)\.\.(\/|$)/ { bad=1 }
    END { exit bad ? 1 : 0 }' || { echo "Error: unsafe archive path." >&2; return 1; }
  unzip -q "$DOWNLOAD_ZIP" -d "$STAGE_DIR"
  if find "$STAGE_DIR" -type l -print | grep -q .; then
    echo "Error: release archive contains symbolic links." >&2
    return 1
  fi
  activate_install_stage

  if [ "$SERVICE" = true ] || [ "$SERVICE_EXISTS" = true ]; then
    install_systemd_unit "$INSTALL_DIR"
  elif [ -s "$CONFIG_VARS_FILE" ]; then
    if [ "$SYSTEM_INSTALL" = true ]; then
      write_env_file "$INSTALL_DIR/dnsmasq-webui.env" "$DEFAULT_ASPNETCORE_URLS"
    fi
    echo "Wrote systemd EnvironmentFile: $INSTALL_DIR/dnsmasq-webui.env. For manual runs, use appsettings.json or explicit environment variables; do not source this file."
  fi

  echo "Configure via appsettings.json or Dnsmasq__* env vars (or use --set / DNSMASQ_WEBUI_* at install)."
  echo "If the app fails to start with TypeLoadException or a glibc error, try: $0 --build-from-source (requires .NET SDK)."
  finish_install
}

# Existing unit files (including local customizations and enablement) stay intact.
# Only new service installations create a unit; configuration is merged separately.
install_systemd_unit() {
  local dir bin env_file unit_file target unit_temp
  dir=$1
  bin="$dir/dnsmasq-webui"
  [ -x "$bin" ] || { echo "Error: installed executable is missing." >&2; return 1; }
  if [ "$SYSTEM_INSTALL" = true ]; then
    env_file=/etc/default/dnsmasq-webui
    unit_file=/etc/systemd/system/dnsmasq-webui.service
    target=multi-user.target
    if [ -s "$CONFIG_VARS_FILE" ] || [ ! -f "$env_file" ]; then
      ENV_ROLLBACK_PATH=$env_file
      ENV_BACKUP=$(mktemp)
      if [ -f "$env_file" ]; then
        ENV_EXISTED=true
        cp -p "$env_file" "$ENV_BACKUP"
      fi
      write_env_file "$env_file" "$DEFAULT_ASPNETCORE_URLS"
    fi
  else
    env_file="$dir/dnsmasq-webui.env"
    unit_file="${HOME}/.config/systemd/user/dnsmasq-webui.service"
    target=default.target
    if [ "$STAGED_ENV_UPDATED" != true ] || [ ! -f "$env_file" ]; then
      write_env_file "$env_file" "$DEFAULT_ASPNETCORE_URLS"
    fi
  fi
  if [ "$SERVICE_EXISTS" = true ]; then
    printf 'Preserved existing service unit and enablement; settings: %s\n' "$env_file"
    return
  fi
  if [ -e "$unit_file" ]; then
    echo "Error: an existing unit could not be identified as this installation: $unit_file" >&2
    return 1
  fi
  # systemd path quoting is independent of shell quoting. Reject ambiguous unit
  # paths rather than producing a service that starts a different executable.
  case "$dir" in
    *[!A-Za-z0-9_./-]*) echo "Error: --service install paths must contain only letters, digits, _, ., / or -." >&2; return 1 ;;
  esac
  mkdir -p "$(dirname "$unit_file")"
  unit_temp=$(mktemp "$(dirname "$unit_file")/.dnsmasq-webui-unit.XXXXXX")
  cat > "$unit_temp" << UNIT
[Unit]
Description=dnsmasq-webui - Web UI for dnsmasq
After=network-online.target
Wants=network-online.target

[Service]
Type=exec
WorkingDirectory=$dir
ExecStart=$bin
EnvironmentFile=$env_file
Restart=on-failure
RestartSec=5

[Install]
WantedBy=$target
UNIT
  chmod 644 "$unit_temp"
  mv "$unit_temp" "$unit_file"
  NEW_UNIT_PATH=$unit_file
  systemctl_for_install daemon-reload
  systemctl_for_install enable dnsmasq-webui.service
  printf 'Installed service: %s (enabled; start it when configuration is ready).\n' "$unit_file"
}

# Parse args
while [ $# -gt 0 ]; do
  case "$1" in
    -h|-?|--help)
      usage
      ;;
    --list)
      LIST=true
      shift
      ;;
    --version)
      shift
      [ $# -gt 0 ] || { echo "Error: --version requires TAG" >&2; exit 1; }
      RELEASE_TAG="$1"
      shift
      ;;
    --update)
      UPDATE=true
      shift
      ;;
    --dir)
      shift
      [ $# -gt 0 ] || { echo "Error: --dir requires DIR" >&2; exit 1; }
      INSTALL_DIR="$1"
      shift
      ;;
    --system)
      SYSTEM_INSTALL=true
      shift
      ;;
    --service)
      SERVICE=true
      shift
      ;;
    --set)
      shift
      [ $# -gt 0 ] || { echo "Error: --set requires KEY=VALUE (e.g. Application__ApplicationTitle=Tree DNS)" >&2; exit 1; }
      validate_assignment "$1"
      printf '%s\n' "$1" >> "$CONFIG_SET_FILE"
      shift
      ;;
    --uninstall)
      UNINSTALL=true
      shift
      ;;
    --purge)
      PURGE=true
      shift
      ;;
    --build-from-source)
      BUILD_FROM_SOURCE=true
      shift
      ;;
    -*)
      echo "Error: unknown option $1" >&2
      usage >&2
      exit 1
      ;;
    *)
      echo "Error: unexpected argument $1" >&2
      usage >&2
      exit 1
      ;;
  esac
done

# Validate option combinations to prevent mistakes
if [ "$PURGE" = true ] && [ "$UNINSTALL" != true ]; then
  echo "Error: --purge must be used with --uninstall. E.g. $0 --uninstall --purge" >&2
  exit 1
fi
if [ "$SYSTEM_INSTALL" = true ] && [ -n "$INSTALL_DIR" ]; then
  echo "Error: --system and --dir cannot be combined." >&2
  exit 1
fi
if [ "$UNINSTALL" = true ]; then
  if [ "$UPDATE" = true ] || [ -n "$RELEASE_TAG" ] || [ "$SERVICE" = true ] || [ "$BUILD_FROM_SOURCE" = true ]; then
    echo "Error: --uninstall cannot be combined with install/update options (--version, --update, --service, --build-from-source). Run uninstall alone, then install if needed." >&2
    exit 1
  fi
  if [ "$LIST" = true ]; then
    echo "Error: --uninstall cannot be combined with --list." >&2
    exit 1
  fi
fi
if [ "$BUILD_FROM_SOURCE" = true ]; then
  if [ "$LIST" = true ]; then
    echo "Error: --build-from-source cannot be combined with --list." >&2
    exit 1
  fi
  if [ -n "$RELEASE_TAG" ] || [ "$UPDATE" = true ]; then
    echo "Error: --build-from-source builds from current source; do not use --version or --update." >&2
    exit 1
  fi
fi
if [ "$LIST" = true ]; then
  if [ "$UNINSTALL" = true ] || [ "$UPDATE" = true ] || [ "$SERVICE" = true ] || [ -n "$RELEASE_TAG" ]; then
    echo "Error: --list lists releases and exits; do not combine with install/uninstall options." >&2
    exit 1
  fi
  list_releases
fi

if [ "$UNINSTALL" = true ]; then
  if [ "$PURGE" = true ] && [ "$SYSTEM_INSTALL" = true ] && [ "$(id -u)" -ne 0 ]; then
    echo "Error: --uninstall --purge --system requires root. Run with sudo." >&2
    exit 1
  fi
  if [ "$PURGE" = true ]; then
    resolve_uninstall_target
  fi
  do_uninstall
  exit 0
fi

if [ "$LIST" = true ]; then
  exit 0
fi

if [ "$UPDATE" = true ]; then
  [ -z "$INSTALL_DIR" ] && INSTALL_DIR="$(default_install_dir)"
  RELEASE_TAG="latest"
fi

# Merge env (DNSMASQ_WEBUI_*) and --set into CONFIG_VARS_FILE for install/service
collect_config

do_install
