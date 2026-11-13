#!/bin/sh
set -eu

if [ ! -x /runner/run-in-container.sh ]; then
  echo "error: /runner/run-in-container.sh is missing or not executable." >&2
  echo "Mount testdata/installer-systemd/vm at /runner:ro." >&2
  exit 2
fi

exec /runner/run-in-container.sh "$@"
