#!/usr/bin/env sh
# Query the DNS server in an isolated Compose fixture until a required answer (or NXDOMAIN)
# appears. This is intentionally separate from the browser test process so DNS readiness is
# observed rather than hidden behind fixed sleeps in Playwright.
set -eu

usage() {
  printf '%s\n' "Usage: $0 --project NAME --compose FILE --server ADDRESS --expect NAME ADDRESS"
  printf '%s\n' "       $0 --project NAME --compose FILE --server ADDRESS --absent NAME"
}

fail() {
  printf '%s\n' "Browser DNS query: $*" >&2
  exit 1
}

PROJECT=""
COMPOSE=""
SERVER=""
MODE=""
NAME=""
ADDRESS=""

while [ $# -gt 0 ]; do
  case "$1" in
    --project)
      shift; [ $# -gt 0 ] || fail "--project requires a value"; PROJECT=$1; shift
      ;;
    --compose)
      shift; [ $# -gt 0 ] || fail "--compose requires a value"; COMPOSE=$1; shift
      ;;
    --server)
      shift; [ $# -gt 0 ] || fail "--server requires a value"; SERVER=$1; shift
      ;;
    --expect)
      shift; [ $# -ge 2 ] || fail "--expect requires NAME and ADDRESS"; MODE=expect; NAME=$1; ADDRESS=$2; shift 2
      ;;
    --absent)
      shift; [ $# -gt 0 ] || fail "--absent requires NAME"; MODE=absent; NAME=$1; shift
      ;;
    -h|--help)
      usage; exit 0
      ;;
    *) fail "unknown argument: $1" ;;
  esac
done

[ -n "$PROJECT" ] || fail "--project is required"
[ -n "$COMPOSE" ] || fail "--compose is required"
[ -n "$SERVER" ] || fail "--server is required"
[ -n "$MODE" ] || fail "choose --expect or --absent"
[ -f "$COMPOSE" ] || fail "compose file does not exist: $COMPOSE"

attempt=0
last_output=""
while [ "$attempt" -lt 30 ]; do
  last_output=$(docker compose -p "$PROJECT" -f "$COMPOSE" exec -T dhcp-client-dns-a nslookup "$NAME" "$SERVER" 2>&1 || true)
  case "$MODE" in
    expect)
      if printf '%s\n' "$last_output" | grep -F -- "$ADDRESS" >/dev/null 2>&1; then
        exit 0
      fi
      ;;
    absent)
      if printf '%s\n' "$last_output" | grep -Eq 'NXDOMAIN|not found|can.t find'; then
        exit 0
      fi
      ;;
  esac
  attempt=$((attempt + 1))
  sleep 1
done

printf '%s\n' "$last_output" >&2
if [ "$MODE" = expect ]; then
  fail "$NAME did not answer with $ADDRESS within 30 seconds"
fi
fail "$NAME did not produce a negative DNS answer within 30 seconds"
