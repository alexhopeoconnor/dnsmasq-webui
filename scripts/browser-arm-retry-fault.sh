#!/usr/bin/env sh
# Arm a one-shot status failure for the authenticated browser proxy fixture. The /data marker
# drives the constrained in-process Testing hook, while the short-lived Nginx rule also proves
# the fixture's public status route is faultable without changing ordinary harness behavior.
set -eu

fail() {
  printf '%s\n' "Browser retry-fault fixture: $*" >&2
  exit 1
}

APP_PROJECT=""
APP_COMPOSE=""
PROXY_PROJECT=""
PROXY_COMPOSE=""
MARKER=""

while [ $# -gt 0 ]; do
  case "$1" in
    --app-project)
      shift; [ $# -gt 0 ] || fail "--app-project requires a value"; APP_PROJECT=$1; shift
      ;;
    --app-compose)
      shift; [ $# -gt 0 ] || fail "--app-compose requires a value"; APP_COMPOSE=$1; shift
      ;;
    --proxy-project)
      shift; [ $# -gt 0 ] || fail "--proxy-project requires a value"; PROXY_PROJECT=$1; shift
      ;;
    --proxy-compose)
      shift; [ $# -gt 0 ] || fail "--proxy-compose requires a value"; PROXY_COMPOSE=$1; shift
      ;;
    --marker)
      shift; [ $# -gt 0 ] || fail "--marker requires a value"; MARKER=$1; shift
      ;;
    *) fail "unknown argument: $1" ;;
  esac
done

case "$APP_PROJECT" in dnsmasq-webui-smoke-*) ;; *) fail "refusing non-isolated app project: $APP_PROJECT" ;; esac
case "$APP_COMPOSE" in /tmp/dnsmasq-webui-smoke.*/compose.smoke.json) ;; *) fail "refusing non-isolated app compose file: $APP_COMPOSE" ;; esac
case "$PROXY_PROJECT" in "$APP_PROJECT"-browser-proxy) ;; *) fail "proxy project does not belong to the isolated app project" ;; esac
[ -f "$APP_COMPOSE" ] || fail "app compose file does not exist: $APP_COMPOSE"
[ -f "$PROXY_COMPOSE" ] || fail "proxy compose file does not exist: $PROXY_COMPOSE"
[ -n "$MARKER" ] || fail "--marker is required"
case "$MARKER" in /data/*) ;; *) fail "marker must stay inside the isolated /data mount: $MARKER" ;; esac

docker compose -p "$APP_PROJECT" -f "$APP_COMPOSE" exec -T app sh -c 'set -eu; : > "$1"' sh "$MARKER"
docker compose -p "$PROXY_PROJECT" -f "$PROXY_COMPOSE" exec -T browser-proxy sh -c '
  set -eu
  cp /opt/fault-status.conf /etc/nginx/fault.d/status.conf
  nginx -s reload
  ( sleep 3; rm -f /etc/nginx/fault.d/status.conf; nginx -s reload ) >/tmp/browser-status-fault.log 2>&1 &
'
