#!/usr/bin/env sh
# Append or remove one uniquely named fixture-only lease in the disposable harness so a
# browser scenario can observe the real server-side lease poll. Existing client leases are
# preserved; only the owned row is removed.
set -eu

fail() { printf 'Browser lease-poll fixture: %s\n' "$*" >&2; exit 1; }

[ "$#" = 5 ] || fail 'expected PROJECT COMPOSE ACTION NAME ADDRESS'
project=$1
compose=$2
action=$3
name=$4
address=$5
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
  append|remove) ;;
  *) fail 'unknown action (expected append or remove)' ;;
esac
case "$name" in
  ''|*[!a-zA-Z0-9.-]*) fail 'invalid fixture lease name' ;;
esac
case "$address" in
  ''|*[!0-9.]*) fail 'invalid fixture lease address' ;;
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

timeout 15s docker compose -p "$project" -f "$compose" exec -T app sh -s -- "$action" "$name" "$address" <<'CONTAINER'
set -eu
action=$1
name=$2
address=$3
conf=${DNSMASQ_CONF:-/data/dnsmasq-test.conf}
leasefile=$(sed -n 's/^[[:space:]]*dhcp-leasefile=//p' "$conf" 2>/dev/null | tail -n 1)
[ -n "$leasefile" ] || leasefile=/data/leases
case "$leasefile" in
  /data/*) ;;
  *) printf 'Browser lease-poll fixture container: refusing non-/data lease file: %s\n' "$leasefile" >&2; exit 1 ;;
esac

case "$action" in
  append)
    [ -f "$leasefile" ] || printf '%s\n' 'Browser lease-poll fixture container: lease file is missing' >&2
    [ -f "$leasefile" ] || exit 1
    if awk -v name="$name" '$4 == name { found = 1 } END { exit found ? 0 : 1 }' "$leasefile"; then
      exit 0
    fi
    epoch=$(($(date +%s) + 3600))
    printf '%s 02:00:00:00:5e:01 %s %s *\n' "$epoch" "$address" "$name" >> "$leasefile"
    ;;
  remove)
    [ -f "$leasefile" ] || exit 0
    tmp=$(mktemp /data/.browser-lease-poll.XXXXXX)
    awk -v name="$name" '$4 != name' "$leasefile" > "$tmp"
    cat "$tmp" > "$leasefile"
    rm -f "$tmp"
    ;;
esac
CONTAINER
