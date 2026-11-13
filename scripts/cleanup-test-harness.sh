#!/usr/bin/env sh
# Remove one retained isolated smoke/interactive harness, never the normal mount.
#
# The mount name and Compose project are validated independently. Docker resources are then
# discovered from the exact Compose project label and must prove ownership before removal:
# containers must be bind-mounted to this mount (or carry matching harness labels), the
# project-derived network must be empty/labelled, and image tags must carry matching
# ownership labels. Compose files are advisory only; a missing or malformed file never
# broadens or blocks the verified cleanup.
set -u

usage() {
  echo "Usage: $0 /tmp/dnsmasq-webui-smoke.XXXXXX dnsmasq-webui-smoke-N" >&2
}

die() {
  echo "Error: $*" >&2
  exit 1
}

warn() {
  echo "Warning: $*" >&2
}

[ "$#" -eq 2 ] || { usage; exit 1; }
mount_dir=$1
project=$2

case "$project" in
  dnsmasq-webui-smoke-*) project_suffix=${project#dnsmasq-webui-smoke-} ;;
  *) die "invalid harness project: $project" ;;
esac
case "$project_suffix" in
  ''|*[!0-9]*) die "invalid harness project: $project" ;;
esac

# Only a single canonical basename directly under /tmp is disposable. The suffix may contain
# letters, digits, dots, underscores and hyphens, but no slash (which also rejects traversal
# and nested paths), whitespace, quotes or other shell-significant characters.
case "$mount_dir" in
  /tmp/dnsmasq-webui-smoke.?*) mount_suffix=${mount_dir#/tmp/dnsmasq-webui-smoke.} ;;
  *) die "refusing non-disposable mount: $mount_dir" ;;
esac
case "$mount_suffix" in
  *[!A-Za-z0-9._-]*|.|..) die "refusing unsafe mount basename: $mount_dir" ;;
esac
[ ! -L "$mount_dir" ] || die "refusing symlinked mount: $mount_dir"

mount_present=false
if [ -e "$mount_dir" ]; then
  [ -d "$mount_dir" ] || die "refusing non-directory mount: $mount_dir"
  resolved_mount=$(CDPATH= cd -- "$mount_dir" && pwd -P) || die "could not resolve mount: $mount_dir"
  [ "$resolved_mount" = "$mount_dir" ] || die "mount must be a canonical path: $mount_dir"
  mount_present=true
fi

for command_name in docker jq mktemp; do
  command -v "$command_name" >/dev/null 2>&1 || die "required command is not available: $command_name"
done

work_dir=$(mktemp -d "${TMPDIR:-/tmp}/dnsmasq-webui-cleanup.XXXXXX") || die "could not create a diagnostics directory"
trap 'rm -rf "$work_dir"' 0
trap 'exit 1' HUP INT TERM

# Compose metadata is not trusted for targeting. Report mismatches for diagnosis only.
compose_file="$mount_dir/compose.smoke.json"
if [ -f "$compose_file" ]; then
  if compose_name=$(jq -er '.name' "$compose_file" 2>/dev/null); then
    [ "$compose_name" = "$project" ] || warn "ignoring mismatched Compose metadata in $compose_file"
  else
    warn "ignoring malformed Compose metadata in $compose_file"
  fi
fi

docker info >/dev/null 2>&1 ||
  die "Docker daemon is unavailable; refusing to treat harness resources as absent (mount retained: $mount_dir)"

cleanup_failed=false
owned_ids=
mount_evidence=false
network="$project-testnet"
network_present=false
network_removable=false
verified_images=

# Container discovery is complete before any mutation. An inspect error other than a
# concurrently deleted container aborts cleanup instead of being mistaken for absence.
if ! container_list=$(docker ps -a --filter "label=com.docker.compose.project=$project" --format '{{.ID}}' 2>"$work_dir/err"); then
  err=$(cat "$work_dir/err")
  die "cannot list project containers for $project: $err"
fi
for container_id in $container_list; do
  if ! container_json=$(docker inspect "$container_id" 2>"$work_dir/err"); then
    err=$(cat "$work_dir/err")
    case "$err" in
      *"No such"*|*"no such"*|*"not found"*) continue ;;
      *) die "cannot inspect container $container_id: $err" ;;
    esac
  fi
  c_inspect_id=$(printf '%s' "$container_json" | jq -r '.[0].Id // empty') ||
    die "could not parse container $container_id identity"
  [ -n "$c_inspect_id" ] || die "container $container_id has no inspect identity"
  c_project=$(printf '%s' "$container_json" | jq -r '(.[0].Config.Labels // {})["com.docker.compose.project"] // empty') ||
    die "could not parse container $container_id metadata"
  c_harness=$(printf '%s' "$container_json" | jq -r '(.[0].Config.Labels // {})["io.dnsmasq-webui.harness"] // empty') ||
    die "could not parse container $container_id harness label"
  c_owned_project=$(printf '%s' "$container_json" | jq -r '(.[0].Config.Labels // {})["io.dnsmasq-webui.project"] // empty') ||
    die "could not parse container $container_id ownership label"
  c_owned_mount=$(printf '%s' "$container_json" | jq -r '(.[0].Config.Labels // {})["io.dnsmasq-webui.mount"] // empty') ||
    die "could not parse container $container_id mount label"
  c_bind_sources=$(printf '%s' "$container_json" | jq -r '.[0].Mounts[]? | select(.Type == "bind") | .Source') ||
    die "could not parse container $container_id mounts"

  invalid_reason=
  [ "$c_project" = "$project" ] || invalid_reason="Compose project label is '$c_project', expected '$project'"
  if [ -z "$invalid_reason" ] && [ -n "$c_harness" ] && [ "$c_harness" != smoke ]; then
    invalid_reason="harness label is '$c_harness'"
  fi
  if [ -z "$invalid_reason" ] && [ -n "$c_owned_project" ] && [ "$c_owned_project" != "$project" ]; then
    invalid_reason="ownership project label is '$c_owned_project'"
  fi
  if [ -z "$invalid_reason" ] && [ -n "$c_owned_mount" ] && [ "$c_owned_mount" != "$mount_dir" ]; then
    invalid_reason="ownership mount label is '$c_owned_mount'"
  fi
  for bind_source in $c_bind_sources; do
    [ "$bind_source" = "$mount_dir" ] ||
      invalid_reason="bind mount source is '$bind_source', expected '$mount_dir'"
  done
  if [ -n "$invalid_reason" ]; then
    echo "Error: refusing to remove container $container_id: $invalid_reason" >&2
    cleanup_failed=true
    continue
  fi
  owned_ids="$owned_ids $c_inspect_id"
  [ -z "$c_bind_sources" ] || mount_evidence=true
done

if ! network_json=$(docker network inspect "$network" 2>"$work_dir/err"); then
  err=$(cat "$work_dir/err")
  case "$err" in
    *"No such"*|*"no such"*|*"not found"*) : ;;
    *) die "cannot inspect network $network: $err" ;;
  esac
else
  network_present=true
  n_name=$(printf '%s' "$network_json" | jq -r '.[0].Name // empty') ||
    die "could not parse network $network metadata"
  n_driver=$(printf '%s' "$network_json" | jq -r '.[0].Driver // empty') ||
    die "could not parse network $network driver"
  n_harness=$(printf '%s' "$network_json" | jq -r '(.[0].Labels // {})["io.dnsmasq-webui.harness"] // empty') ||
    die "could not parse network $network harness label"
  n_owned_project=$(printf '%s' "$network_json" | jq -r '(.[0].Labels // {})["io.dnsmasq-webui.project"] // empty') ||
    die "could not parse network $network ownership label"
  n_owned_mount=$(printf '%s' "$network_json" | jq -r '(.[0].Labels // {})["io.dnsmasq-webui.mount"] // empty') ||
    die "could not parse network $network mount label"
  n_endpoints=$(printf '%s' "$network_json" | jq -r '.[0].Containers // {} | keys[]') ||
    die "could not parse network $network endpoints"

  network_refusal=
  if [ "$n_name" != "$network" ]; then
    network_refusal="network name metadata is '$n_name', expected '$network'"
  elif [ -n "$n_harness$n_owned_project$n_owned_mount" ]; then
    if [ "$n_harness" = smoke ] && [ "$n_owned_project" = "$project" ] && [ "$n_owned_mount" = "$mount_dir" ]; then
      network_removable=true
    else
      network_refusal="harness ownership labels do not match"
    fi
  elif [ "$n_driver" != bridge ]; then
    network_refusal="legacy network driver is '$n_driver', expected bridge"
  elif [ -n "$n_endpoints" ] && [ "$mount_evidence" != true ]; then
    network_refusal="legacy network endpoints do not prove the bind mount"
  else
    # Legacy smoke runs created this exact project-derived network without labels. The exact
    # name, the numeric project suffix and (when endpoints exist) a verified bind mount are
    # the available ownership evidence.
    network_removable=true
  fi

  if [ -z "$network_refusal" ]; then
    for endpoint in $n_endpoints; do
      case " $owned_ids " in
        *" $endpoint "*) : ;;
        *) network_refusal="foreign endpoint $endpoint" ;;
      esac
    done
  fi
  if [ -n "$network_refusal" ]; then
    echo "Error: refusing to remove network $network: $network_refusal" >&2
    cleanup_failed=true
    network_removable=false
  fi
fi

# Compose v2 and v1 use different default project/service separators. Only these exact tags
# are considered; unrelated tags and image IDs are never enumerated or removed.
for image_tag in "${project}-app" "${project}_app"; do
  if ! image_json=$(docker image inspect "$image_tag" 2>"$work_dir/err"); then
    err=$(cat "$work_dir/err")
    case "$err" in
      *"No such"*|*"no such"*|*"not found"*) continue ;;
      *) die "cannot inspect image $image_tag: $err" ;;
    esac
  fi
  i_project=$(printf '%s' "$image_json" | jq -r '(.[0].Config.Labels // {})["com.docker.compose.project"] // empty') ||
    die "could not parse image $image_tag project label"
  i_service=$(printf '%s' "$image_json" | jq -r '(.[0].Config.Labels // {})["com.docker.compose.service"] // empty') ||
    die "could not parse image $image_tag service label"
  i_harness=$(printf '%s' "$image_json" | jq -r '(.[0].Config.Labels // {})["io.dnsmasq-webui.harness"] // empty') ||
    die "could not parse image $image_tag harness label"
  i_owned_project=$(printf '%s' "$image_json" | jq -r '(.[0].Config.Labels // {})["io.dnsmasq-webui.project"] // empty') ||
    die "could not parse image $image_tag ownership label"
  i_owned_mount=$(printf '%s' "$image_json" | jq -r '(.[0].Config.Labels // {})["io.dnsmasq-webui.mount"] // empty') ||
    die "could not parse image $image_tag mount label"

  image_identity=false
  if [ "$i_project" = "$project" ] && [ "$i_service" = app ]; then
    image_identity=true
  fi
  if [ "$i_harness" = smoke ] && [ "$i_owned_project" = "$project" ] && [ "$i_owned_mount" = "$mount_dir" ]; then
    image_identity=true
  fi
  image_invalid=
  if [ -n "$i_project" ] && [ "$i_project" != "$project" ]; then
    image_invalid="Compose project label is '$i_project', expected '$project'"
  elif [ -n "$i_service" ] && [ "$i_service" != app ]; then
    image_invalid="Compose service label is '$i_service', expected 'app'"
  elif [ -n "$i_harness" ] && [ "$i_harness" != smoke ]; then
    image_invalid="harness label is '$i_harness'"
  elif [ -n "$i_owned_project" ] && [ "$i_owned_project" != "$project" ]; then
    image_invalid="ownership project label is '$i_owned_project'"
  elif [ -n "$i_owned_mount" ] && [ "$i_owned_mount" != "$mount_dir" ]; then
    image_invalid="ownership mount label is '$i_owned_mount'"
  fi
  if [ "$image_identity" != true ] || [ -n "$image_invalid" ]; then
    [ -n "$image_invalid" ] || image_invalid="ownership labels do not identify $project"
    echo "Error: refusing to remove image $image_tag: $image_invalid" >&2
    cleanup_failed=true
  else
    verified_images="$verified_images $image_tag"
  fi
done

# Mutations only target identities captured above. Every step is attempted so one failure
# does not hide the others; the aggregate result decides whether the mount is retained.
for container_id in $owned_ids; do
  if ! remove_output=$(docker rm -f "$container_id" 2>&1); then
    case "$remove_output" in
      *"No such"*|*"no such"*|*"not found"*) : ;;
      *) echo "Error: cannot remove container $container_id: $remove_output" >&2; cleanup_failed=true ;;
    esac
  fi
done

if [ "$network_present" = true ] && [ "$network_removable" = true ]; then
  if ! network_json=$(docker network inspect "$network" 2>"$work_dir/err"); then
    err=$(cat "$work_dir/err")
    case "$err" in
      *"No such"*|*"no such"*|*"not found"*) : ;;
      *) echo "Error: cannot re-inspect network $network: $err" >&2; cleanup_failed=true ;;
    esac
  else
    n_endpoints=$(printf '%s' "$network_json" | jq -r '.[0].Containers // {} | keys[]') ||
      die "could not parse network $network endpoints before removal"
    foreign_endpoint=
    for endpoint in $n_endpoints; do
      case " $owned_ids " in
        *" $endpoint "*) : ;;
        *) foreign_endpoint="$endpoint" ;;
      esac
    done
    if [ -n "$foreign_endpoint" ]; then
      echo "Error: refusing to remove network $network: foreign endpoint $foreign_endpoint" >&2
      cleanup_failed=true
    elif ! remove_output=$(docker network rm "$network" 2>&1); then
      case "$remove_output" in
        *"No such"*|*"no such"*|*"not found"*) : ;;
        *) echo "Error: cannot remove network $network: $remove_output" >&2; cleanup_failed=true ;;
      esac
    fi
  fi
fi

for image_tag in $verified_images; do
  if ! remove_output=$(docker image rm "$image_tag" 2>&1); then
    case "$remove_output" in
      *"No such"*|*"no such"*|*"not found"*) : ;;
      *) echo "Error: cannot remove image tag $image_tag: $remove_output" >&2; cleanup_failed=true ;;
    esac
  fi
done

# Verify that nothing verified above was left behind. An inspect error during verification is
# itself a failure; it is never interpreted as successful absence.
if ! leftover_ids=$(docker ps -a --filter "label=com.docker.compose.project=$project" --format '{{.ID}}' 2>"$work_dir/err"); then
  err=$(cat "$work_dir/err")
  echo "Error: cannot verify remaining containers for $project: $err" >&2
  cleanup_failed=true
else
  for leftover_id in $leftover_ids; do
    echo "Error: container remains after cleanup: $leftover_id" >&2
    cleanup_failed=true
  done
fi

if docker network inspect "$network" >/dev/null 2>"$work_dir/err"; then
  echo "Error: network remains after cleanup: $network" >&2
  cleanup_failed=true
else
  err=$(cat "$work_dir/err")
  case "$err" in
    *"No such"*|*"no such"*|*"not found"*) : ;;
    *) echo "Error: cannot verify network $network: $err" >&2; cleanup_failed=true ;;
  esac
fi

for image_tag in "${project}-app" "${project}_app"; do
  if docker image inspect "$image_tag" >/dev/null 2>"$work_dir/err"; then
    echo "Error: image tag remains after cleanup: $image_tag" >&2
    cleanup_failed=true
  else
    err=$(cat "$work_dir/err")
    case "$err" in
      *"No such"*|*"no such"*|*"not found"*) : ;;
      *) echo "Error: cannot verify image $image_tag: $err" >&2; cleanup_failed=true ;;
    esac
  fi
done

if [ "$cleanup_failed" = true ]; then
  echo "Error: harness cleanup is incomplete for $project; retained mount: $mount_dir" >&2
  exit 1
fi

if [ "$mount_present" = true ]; then
  [ ! -L "$mount_dir" ] || { echo "Error: mount became a symlink during cleanup: $mount_dir" >&2; exit 1; }
  resolved_mount=$(CDPATH= cd -- "$mount_dir" && pwd -P) || {
    echo "Error: mount disappeared during cleanup: $mount_dir" >&2
    exit 1
  }
  [ "$resolved_mount" = "$mount_dir" ] || {
    echo "Error: mount is no longer canonical during cleanup: $mount_dir" >&2
    exit 1
  }
  # Snapshots may be root-owned and private. Only the validated disposable mount is exposed
  # to this cleanup container; no global Docker prune is performed.
  if ! docker run --rm --network none --mount "type=bind,src=$mount_dir,dst=/target" \
    alpine:3.20 sh -c 'find /target -mindepth 1 -depth -delete'; then
    echo "Error: could not remove disposable mount contents: $mount_dir" >&2
    exit 1
  fi
  if ! rmdir "$mount_dir"; then
    echo "Error: could not remove disposable mount directory: $mount_dir" >&2
    exit 1
  fi
  echo "Removed harness $project and $mount_dir (shared build cache retained)."
else
  echo "Removed harness $project Docker resources; mount was already absent: $mount_dir"
fi
