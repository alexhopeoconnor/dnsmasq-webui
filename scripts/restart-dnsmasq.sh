#!/bin/sh
# Restart the disposable container's daemon without assuming a fixed delay is enough for a
# listener socket to be released. This is intentionally a Docker-harness helper, not a host
# service-management replacement; production installations should use systemctl instead.
set -eu

conf=${DNSMASQ_CONF:-/data/dnsmasq-test.conf}

# Fail promptly for an invalid candidate rather than disguising it as a listener-release race.
dnsmasq --test --conf-file="$conf"

pkill -TERM -x dnsmasq >/dev/null 2>&1 || true

# A daemon that has just received TERM can retain its socket briefly. Retrying only the known
# listener-release error is safer than polling pgrep: a dead child reparented to the app can
# remain a zombie even though its socket has already been released. Other launch errors must
# reach the caller immediately so the application's rollback path can recover safely.
output=$(mktemp /tmp/dnsmasq-restart.XXXXXX)
trap 'rm -f "$output"' EXIT HUP INT TERM
attempt=0
while [ "$attempt" -lt 50 ]; do
  if dnsmasq --conf-file="$conf" >"$output" 2>&1; then
    exit 0
  fi

  if ! grep -Fq 'Address already in use' "$output"; then
    cat "$output" >&2
    exit 1
  fi

  attempt=$((attempt + 1))
  sleep 0.1
done

cat "$output" >&2
printf '%s\n' "dnsmasq did not release its listener within 5 seconds" >&2
exit 1
