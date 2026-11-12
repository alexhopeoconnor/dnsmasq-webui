#!/usr/bin/env sh
# Remove one retained isolated smoke/interactive harness, never the normal mount.
set -eu
[ "$#" -eq 2 ] || { echo "Usage: $0 /tmp/dnsmasq-webui-smoke.XXXXXX PROJECT" >&2; exit 1; }
mount_dir=$1
project=$2
case "$mount_dir" in
  /tmp/dnsmasq-webui-smoke.*) ;;
  *) echo "Error: refusing non-disposable mount: $mount_dir" >&2; exit 1 ;;
esac
case "$project" in
  dnsmasq-webui-smoke-*)
    project_suffix=${project#dnsmasq-webui-smoke-}
    case "$project_suffix" in ''|*[!0-9]*) echo "Error: invalid harness project." >&2; exit 1 ;; esac ;;
  *) echo "Error: invalid harness project." >&2; exit 1 ;;
esac
[ ! -L "$mount_dir" ] || { echo "Error: refusing symlinked mount." >&2; exit 1; }
if [ ! -d "$mount_dir" ]; then
  echo "Harness mount is already absent: $mount_dir"
  exit 0
fi
resolved_mount=$(CDPATH= cd -- "$mount_dir" && pwd -P)
[ "$resolved_mount" = "$mount_dir" ] || { echo "Error: mount must be a canonical path." >&2; exit 1; }
compose_file="$mount_dir/compose.smoke.json"
if [ -f "$compose_file" ]; then
  # Do not let a mismatched argument remove a different Compose project.
  [ "$(jq -r '.name' "$compose_file")" = "$project" ] || {
    echo "Error: project does not match the retained Compose configuration." >&2; exit 1;
  }
  docker compose -p "$project" -f "$compose_file" down --remove-orphans --rmi local
fi
network="$project-testnet"
if docker network inspect "$network" >/dev/null 2>&1; then
  docker network rm "$network"
fi
# Snapshots may be root-owned and private. Only the validated disposable mount
# is exposed to this cleanup container; no global Docker prune is performed.
docker run --rm --network none --mount "type=bind,src=$mount_dir,dst=/target" \
  alpine:3.20 sh -c 'find /target -mindepth 1 -depth -delete'
rmdir "$mount_dir"
echo "Removed harness $project and $mount_dir (shared build cache retained)."
