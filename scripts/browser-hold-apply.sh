#!/usr/bin/env sh
# Deterministically hold the disposable app's restart helper so a browser scenario can
# observe the real busy-save state. This only replaces /app/restart-dnsmasq.sh inside the
# validated isolated container; the host service and repository restart script are untouched.
set -eu

fail() { printf 'Browser hold-apply fixture: %s\n' "$*" >&2; exit 1; }

[ "$#" = 3 ] || fail 'expected PROJECT COMPOSE ACTION'
project=$1
compose=$2
action=$3
case "$project" in
  dnsmasq-webui-smoke-*) ;;
  *) fail 'refusing non-isolated project' ;;
esac
case "$compose" in
  /tmp/dnsmasq-webui-smoke.*/compose.smoke.json) ;;
  *) fail 'refusing non-isolated compose file' ;;
esac
[ -f "$compose" ] || fail 'compose file is missing'
mount_dir=$(CDPATH= cd -- "$(dirname -- "$compose")" && pwd)
case "$mount_dir" in
  /tmp/dnsmasq-webui-smoke.*) ;;
  *) fail 'refusing non-isolated mount' ;;
esac
case "$action" in
  arm|observe|release|disarm) ;;
  *) fail 'unknown action (expected arm, observe, release or disarm)' ;;
esac
command -v timeout >/dev/null 2>&1 || fail 'timeout is required for bounded fixture commands'

container=$(docker compose -p "$project" -f "$compose" ps -q app)
[ -n "$container" ] || fail 'isolated app container is not running'

label() {
  docker inspect --format "{{index .Config.Labels \"$1\"}}" "$container"
}

[ "$(label com.docker.compose.project)" = "$project" ] || fail 'compose project label does not match'
[ "$(label com.docker.compose.project.config_files)" = "$compose" ] || fail 'compose config label does not match'
[ "$(label io.dnsmasq-webui.harness)" = "smoke" ] || fail 'harness ownership label is missing'
[ "$(label io.dnsmasq-webui.project)" = "$project" ] || fail 'project ownership label does not match'
[ "$(label io.dnsmasq-webui.mount)" = "$mount_dir" ] || fail 'mount ownership label does not match'

data_source=$(docker inspect --format '{{range .Mounts}}{{if eq .Destination "/data"}}{{.Source}}{{end}}{{end}}' "$container")
[ "$data_source" = "$mount_dir" ] || fail 'container /data bind mount does not match the isolated mount'

run_in_app() {
  timeout 15s docker compose -p "$project" -f "$compose" exec -T app sh -s -- "$1"
}

run_in_app "$action" <<'CONTAINER'
set -eu
action=$1
wrapper=/app/restart-dnsmasq.sh
original=/data/.browser-hold-apply-original
release=/data/.browser-hold-apply-release
waiting=/data/.browser-hold-apply-waiting
pidfile=/data/.browser-hold-apply-pid

die() { printf 'Browser hold-apply fixture container: %s\n' "$*" >&2; exit 1; }

case "$action" in
  arm)
    [ ! -e "$original" ] || die 'hold-apply is already armed; disarm first'
    [ -x "$wrapper" ] || die 'restart helper is not executable'
    rm -f "$release" "$waiting" "$pidfile"
    cp -p "$wrapper" "$original"
    cat > "$wrapper" <<'WRAPPER'
#!/bin/sh
set -eu
wrapper=/app/restart-dnsmasq.sh
release=/data/.browser-hold-apply-release
waiting=/data/.browser-hold-apply-waiting
original=/data/.browser-hold-apply-original
pidfile=/data/.browser-hold-apply-pid

printf '%s\n' "$$" > "$pidfile"
if [ ! -e "$release" ]; then
  : > "$waiting"
  attempt=0
  while [ ! -e "$release" ] && [ "$attempt" -lt 120 ]; do
    sleep 0.1
    attempt=$((attempt + 1))
  done
  rm -f "$waiting"
fi
set +e
"$original" "$@"
status=$?
set -e
cp -p "$original" "$wrapper"
chmod 755 "$wrapper"
exit "$status"
WRAPPER
    chmod 755 "$wrapper"
    ;;
  observe)
    [ -e "$original" ] || die 'hold-apply is not armed'
    attempt=0
    while [ ! -e "$waiting" ] && [ "$attempt" -lt 100 ]; do
      sleep 0.1
      attempt=$((attempt + 1))
    done
    [ -e "$waiting" ] || die 'the restart helper did not enter the held state'
    ;;
  release)
    : > "$release"
    attempt=0
    while [ -e "$waiting" ] && [ "$attempt" -lt 100 ]; do
      sleep 0.1
      attempt=$((attempt + 1))
    done
    [ ! -e "$waiting" ] || die 'the restart helper did not leave the held state'
    ;;
  disarm)
    if [ -e "$original" ]; then
      # Restore the app-visible helper before touching the backup. Any wrapper that was
      # already invoked keeps using the /data copy until its observed process exits.
      cp -p "$original" "$wrapper"
      chmod 755 "$wrapper"
      : > "$release"

      attempt=0
      observed=0
      while [ "$attempt" -lt 100 ]; do
        if [ -e "$waiting" ] || [ -e "$pidfile" ]; then
          observed=1
        fi
        pid=""
        [ ! -e "$pidfile" ] || pid=$(cat "$pidfile" 2>/dev/null || true)
        pid_alive=false
        if [ -n "$pid" ] && [ -d "/proc/$pid" ]; then
          pid_alive=true
        fi
        if [ "$observed" = 1 ] && [ ! -e "$waiting" ] && [ "$pid_alive" = false ]; then
          break
        fi
        sleep 0.1
        attempt=$((attempt + 1))
      done

      # Give an in-flight invocation a short chance to publish its pid before removing
      # the backup when no wrapper was observed at all.
      if [ "$observed" = 0 ]; then
        attempt=0
        while [ "$attempt" -lt 5 ] && [ ! -e "$waiting" ] && [ ! -e "$pidfile" ]; do
          sleep 0.1
          attempt=$((attempt + 1))
        done
        if [ -e "$waiting" ] || [ -e "$pidfile" ]; then
          observed=1
        fi
      fi

      if [ "$observed" = 1 ]; then
        pid=""
        [ ! -e "$pidfile" ] || pid=$(cat "$pidfile" 2>/dev/null || true)
        [ -z "$pid" ] || [ ! -d "/proc/$pid" ] || die 'the restart helper is still running'
        [ ! -e "$waiting" ] || die 'the restart helper is still waiting'
      fi
      rm -f "$original" "$pidfile"
    fi
    rm -f "$release" "$waiting" "$pidfile"
    ;;
esac
CONTAINER
