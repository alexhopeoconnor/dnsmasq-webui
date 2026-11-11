#!/usr/bin/env sh
# Arm exactly one post-write dnsmasq restart failure in the disposable app container.
# The wrapper allows validation calls through, fails the next daemon launch, restores the real
# binary before recovery begins, and therefore lets the application's rollback path prove itself.
set -eu

fail() {
  printf '%s\n' "Browser apply-failure fixture: $*" >&2
  exit 1
}

PROJECT=""
COMPOSE=""
while [ $# -gt 0 ]; do
  case "$1" in
    --project)
      shift; [ $# -gt 0 ] || fail "--project requires a value"; PROJECT=$1; shift
      ;;
    --compose)
      shift; [ $# -gt 0 ] || fail "--compose requires a value"; COMPOSE=$1; shift
      ;;
    *) fail "unknown argument: $1" ;;
  esac
done

case "$PROJECT" in dnsmasq-webui-smoke-*) ;; *) fail "refusing non-isolated project: $PROJECT" ;; esac
case "$COMPOSE" in /tmp/dnsmasq-webui-smoke.*/compose.smoke.json) ;; *) fail "refusing non-isolated compose file: $COMPOSE" ;; esac
[ -f "$COMPOSE" ] || fail "compose file does not exist: $COMPOSE"

docker compose -p "$PROJECT" -f "$COMPOSE" exec -T app sh -c '
  set -eu
  target=$(command -v dnsmasq)
  real="$target.browser-acceptance-real"
  [ ! -e "$real" ] || { echo "apply fault is already armed" >&2; exit 1; }
  mv "$target" "$real"
  printf "%s\n" \
    "#!/bin/sh" \
    "if [ \"\${1:-}\" = \"--test\" ] || [ \"\${1:-}\" = \"--version\" ]; then exec \"\$0.browser-acceptance-real\" \"\$@\"; fi" \
    "mv \"\$0.browser-acceptance-real\" \"\$0\"" \
    "exit 1" > "$target"
  chmod 755 "$target"
'
