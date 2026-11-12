#!/usr/bin/env sh
# Create and compare a distinct pre-restore state inside an acknowledged disposable harness.
set -eu
fail() { printf 'Browser manual-restore fixture: %s\n' "$*" >&2; exit 1; }
[ "$#" = 5 ] || fail 'expected PROJECT COMPOSE ACTION NAME ADDRESS'
project=$1
compose=$2
action=$3
name=$4
address=$5
case "$project" in dnsmasq-webui-smoke-*) ;; *) fail 'refusing non-isolated project' ;; esac
case "$compose" in /tmp/dnsmasq-webui-smoke.*/compose.smoke.json) ;; *) fail 'refusing non-isolated compose file' ;; esac
[ -f "$compose" ] || fail 'compose file is missing'
case "$action" in snapshot|prepare|verify|cleanup) ;; *) fail 'unknown action' ;; esac
case "$name" in ''|*[!a-zA-Z0-9.-]*) fail 'invalid fixture name' ;; esac
case "$address" in ''|*[!0-9.]*) fail 'invalid fixture address' ;; esac
docker compose -p "$project" -f "$compose" exec -T app sh -s -- "$action" "$name" "$address" <<'CONTAINER'
set -eu
target=/data/zz-dnsmasq-webui.conf
original=/data/.browser-manual-restore-original
expected=/data/.browser-manual-restore-expected
metadata=/data/.browser-manual-restore-metadata
case "$1" in
  snapshot)
    [ ! -e "$original" ]
    cp -p "$target" "$original"
    ;;
  prepare)
    # The preceding deliberate apply fault blocked automatic file recovery with an empty
    # directory. Remove only that obstacle, then establish a valid newer live state.
    [ -d "$target" ] && rmdir "$target"
    cp -p "$original" "$target"
    printf 'address=/%s/%s\n' "$2" "$3" >> "$target"
    /app/restart-dnsmasq.sh
    cp -p "$target" "$expected"
    stat -c '%a:%u:%g' "$target" > "$metadata"
    ;;
  verify)
    cmp "$expected" "$target"
    [ "$(stat -c '%a:%u:%g' "$target")" = "$(cat "$metadata")" ]
    ;;
  cleanup)
    if [ -e "$original" ]; then
      if [ -d "$target" ]; then rmdir "$target"; fi
      cp -p "$original" "$target"
      /app/restart-dnsmasq.sh
      rm -f "$original" "$expected" "$metadata" /data/.browser-manual-failed-config
    fi
    ;;
esac
CONTAINER
