#!/bin/sh
# If DNSMASQ_CONF is set, run dnsmasq in the background (same container as the app).
# Container main process is the app (exec below).
# This is deliberately test-only. The smoke harness uses it to prove the application's atomic
# writer applies explicit modes even when the application process itself has umask 0077.
if [ -n "${DNSMASQ_WEBUI_TEST_UMASK:-}" ]; then
  case "$DNSMASQ_WEBUI_TEST_UMASK" in
    [0-7][0-7][0-7]|0[0-7][0-7][0-7]) ;;
    *) echo "Invalid DNSMASQ_WEBUI_TEST_UMASK (expected 077 or 0077)" >&2; exit 64 ;;
  esac
  umask "$DNSMASQ_WEBUI_TEST_UMASK"
  # The marker is written only in the disposable test harness and verifies the inherited
  # process umask without changing production container behavior.
  umask > /tmp/dnsmasq-webui-test-umask
fi
if [ -n "$DNSMASQ_CONF" ]; then
  # Ensure dnsmasq log file exists and is writable (dnsmasq may drop to dnsmasq user)
  touch /data/dnsmasq.log 2>/dev/null && chmod a+rw /data/dnsmasq.log 2>/dev/null || true
  dnsmasq -k --conf-file="$DNSMASQ_CONF" &
fi
exec dotnet DnsmasqWebUI.dll
