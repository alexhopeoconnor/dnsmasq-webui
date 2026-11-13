#!/usr/bin/env sh
# Real-Docker integration check for cleanup-test-harness.sh.
#
# This script is intentionally not part of test-shell.sh because it creates and removes
# Docker resources. The coordinator runs it after review. It creates only uniquely named
# disposable fixtures under /tmp; uniqueness plus explicit pre-existence checks establish
# ownership, so it never addresses an existing harness project or mount.
set -eu

SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
REPO_ROOT=$(CDPATH= cd -- "$SCRIPT_DIR/.." && pwd)
CLEANUP="$SCRIPT_DIR/cleanup-test-harness.sh"
IMAGE=alpine:3.20
ARTIFACT_DIR=${ARTIFACT_DIR:-"$REPO_ROOT/artifacts/reliability/final-completion/cleanup"}

fail() {
  echo "Integration cleanup test failed: $*" >&2
  exit 1
}

for command_name in docker jq tee; do
  command -v "$command_name" >/dev/null 2>&1 || fail "required command is not available: $command_name"
done
[ -x "$CLEANUP" ] || fail "missing executable cleanup script: $CLEANUP"
docker info >/dev/null 2>&1 || fail "Docker daemon is unavailable"
docker image inspect "$IMAGE" >/dev/null 2>&1 || fail "required fixture image is unavailable: $IMAGE"
mkdir -p "$ARTIFACT_DIR"

stamp=$(date +%s)
mount_a="/tmp/dnsmasq-webui-smoke.integration-new-$stamp-$$"
mount_b="/tmp/dnsmasq-webui-smoke.integration-legacy-$stamp-$$"
project_a="dnsmasq-webui-smoke-$$${stamp}0"
project_b="dnsmasq-webui-smoke-$$${stamp}1"
unrelated_tag="dnsmasq-webui-smoke-integration-unrelated-$stamp-$$"
INVENTORY="$ARTIFACT_DIR/docker-integration-$stamp-$$.log"
created_containers=
created_networks=
created_images=
created_mounts=

case "$mount_a$mount_b" in
  /tmp/dnsmasq-webui-smoke.integration-*) ;;
  *) fail "refusing to use a non-disposable fixture mount" ;;
esac

fixture_cleanup() {
  rc=$?
  for container_name in $created_containers; do
    docker rm -f "$container_name" >/dev/null 2>&1 || :
  done
  for network_name in $created_networks; do
    docker network rm "$network_name" >/dev/null 2>&1 || :
  done
  for image_name in $created_images; do
    docker image rm "$image_name" >/dev/null 2>&1 || :
  done
  for fixture_mount in $created_mounts; do
    rm -rf -- "$fixture_mount" >/dev/null 2>&1 || :
  done
  exit "$rc"
}
trap fixture_cleanup 0
trap 'exit 1' HUP INT TERM

check_absent() {
  fixture_project=$1
  fixture_mount=$2
  [ ! -e "$fixture_mount" ] || fail "fixture mount already exists: $fixture_mount"
  if docker inspect "$fixture_project-app" >/dev/null 2>&1; then
    fail "fixture container already exists: $fixture_project-app"
  fi
  if docker inspect "$fixture_project-client" >/dev/null 2>&1; then
    fail "fixture container already exists: $fixture_project-client"
  fi
  if docker network inspect "$fixture_project-testnet" >/dev/null 2>&1; then
    fail "fixture network already exists: $fixture_project-testnet"
  fi
  if docker image inspect "$fixture_project-app" >/dev/null 2>&1; then
    fail "fixture image already exists: $fixture_project-app"
  fi
}

inventory() {
  phase=$1
  inv_project=$2
  inv_mount=$3
  {
    echo "== $phase: project=$inv_project mount=$inv_mount =="
    docker ps -a --filter "label=com.docker.compose.project=$inv_project" \
      --format 'container: {{.ID}} {{.Names}} {{.Image}}' || true
    docker network inspect "$inv_project-testnet" \
      --format 'network: {{.Id}} {{.Name}} {{json .Containers}}' 2>/dev/null ||
      echo 'network: absent'
    docker image inspect "${inv_project}-app" \
      --format 'image target: {{.Id}} {{json .RepoTags}}' 2>/dev/null ||
      echo 'image target: absent'
    docker image inspect "$unrelated_tag" \
      --format 'image unrelated: {{.Id}} {{json .RepoTags}}' 2>/dev/null ||
      echo 'image unrelated: absent'
    if [ -e "$inv_mount" ]; then
      echo 'mount: present'
    else
      echo 'mount: absent'
    fi
  } | tee -a "$INVENTORY"
}

check_absent "$project_a" "$mount_a"
check_absent "$project_b" "$mount_b"
if docker image inspect "$unrelated_tag" >/dev/null 2>&1; then
  fail "fixture image tag already exists: $unrelated_tag"
fi
echo "Integration fixtures: project_a=$project_a project_b=$project_b"
echo "Integration inventory: $INVENTORY"

# A disposable image with matching ownership labels, plus a second unrelated tag on the same
# image. Cleanup must remove only the verified project tag and preserve the other reference.
seed_id=$(docker create "$IMAGE" true)
created_containers="$created_containers $seed_id"
docker commit \
  --change "LABEL com.docker.compose.project=$project_a" \
  --change "LABEL com.docker.compose.service=app" \
  --change "LABEL io.dnsmasq-webui.harness=smoke" \
  --change "LABEL io.dnsmasq-webui.project=$project_a" \
  --change "LABEL io.dnsmasq-webui.mount=$mount_a" \
  "$seed_id" "$project_a-app" >/dev/null
created_images="$created_images $project_a-app"
docker rm "$seed_id" >/dev/null
docker tag "$project_a-app" "$unrelated_tag"
created_images="$created_images $unrelated_tag"
disposable_image_id=$(docker image inspect "$project_a-app" --format '{{.Id}}')

mkdir -m 700 "$mount_a"
created_mounts="$created_mounts $mount_a"
printf 'fixture data\n' > "$mount_a/data"

# New-style fixture: labelled external network, labelled container plus a service without a
# bind mount. The mount is deliberately removed before cleanup to prove that only filesystem
# cleanup is skipped while owned Docker resources are still removed.
docker run -d --name "$project_a-app" \
  --label "com.docker.compose.project=$project_a" \
  --label com.docker.compose.service=app \
  --label io.dnsmasq-webui.harness=smoke \
  --label "io.dnsmasq-webui.project=$project_a" \
  --label "io.dnsmasq-webui.mount=$mount_a" \
  --mount "type=bind,src=$mount_a,dst=/data" \
  "$IMAGE" sleep 300 >/dev/null
created_containers="$created_containers $project_a-app"
docker run -d --name "$project_a-client" \
  --label "com.docker.compose.project=$project_a" \
  --label com.docker.compose.service=client \
  "$IMAGE" sleep 300 >/dev/null
created_containers="$created_containers $project_a-client"
docker network create \
  --label io.dnsmasq-webui.harness=smoke \
  --label "io.dnsmasq-webui.project=$project_a" \
  --label "io.dnsmasq-webui.mount=$mount_a" \
  "$project_a-testnet" >/dev/null
created_networks="$created_networks $project_a-testnet"
docker network connect "$project_a-testnet" "$project_a-app"
docker network connect "$project_a-testnet" "$project_a-client"

# Prove the fixture models Docker's short ps IDs against full network endpoint IDs. The
# cleanup script resolves ownership through the full inspect ID; this check makes the real
# integration lane cover that distinction.
ps_short=$(docker ps -q \
  --filter "label=com.docker.compose.project=$project_a" \
  --filter label=com.docker.compose.service=app)
inspect_full=$(docker inspect --format '{{.Id}}' "$ps_short")
[ -n "$inspect_full" ] || fail "could not inspect fixture container"
network_ids=$(docker network inspect \
  --format '{{range $key, $value := .Containers}}{{$key}}{{"\n"}}{{end}}' \
  "$project_a-testnet")
printf '%s\n' "$network_ids" | grep -Fxq "$inspect_full" ||
  fail "network endpoint key is not the full inspect ID (ps=$ps_short inspect=$inspect_full)"
printf 'Fixture IDs: ps=%s inspect=%s\n' "$ps_short" "$inspect_full"

inventory 'before mount removal' "$project_a" "$mount_a"
docker stop "$project_a-app" >/dev/null
rm -rf "$mount_a"
[ ! -e "$mount_a" ] || fail "could not remove fixture mount before cleanup"
inventory 'before cleanup with mount absent' "$project_a" "$mount_a"

"$CLEANUP" "$mount_a" "$project_a" || fail "new-style fixture cleanup failed"
[ ! -e "$mount_a" ] || fail "new-style fixture mount was retained"
docker inspect "$project_a-app" >/dev/null 2>&1 && fail "new-style fixture container was retained"
docker inspect "$project_a-client" >/dev/null 2>&1 && fail "new-style client container was retained"
docker network inspect "$project_a-testnet" >/dev/null 2>&1 && fail "new-style fixture network was retained"
docker image inspect "$project_a-app" >/dev/null 2>&1 && fail "verified project image tag was retained"
[ "$(docker image inspect "$unrelated_tag" --format '{{.Id}}')" = "$disposable_image_id" ] ||
  fail "unrelated image tag was removed or retargeted"
inventory 'after new-style cleanup' "$project_a" "$mount_a"
"$CLEANUP" "$mount_a" "$project_a" || fail "new-style fixture cleanup is not idempotent"

# Legacy fixture: no harness labels on the network, only the Compose project label and the
# bind mount. The exact project-derived network name is the legacy ownership evidence. The
# mount remains present so filesystem cleanup is exercised here too.
mkdir -m 700 "$mount_b"
created_mounts="$created_mounts $mount_b"
printf 'legacy fixture data\n' > "$mount_b/data"
docker run -d --name "$project_b-app" \
  --label "com.docker.compose.project=$project_b" \
  --label com.docker.compose.service=app \
  --mount "type=bind,src=$mount_b,dst=/data" \
  "$IMAGE" sleep 300 >/dev/null
created_containers="$created_containers $project_b-app"
docker network create "$project_b-testnet" >/dev/null
created_networks="$created_networks $project_b-testnet"
docker network connect "$project_b-testnet" "$project_b-app"

inventory 'before legacy cleanup' "$project_b" "$mount_b"
"$CLEANUP" "$mount_b" "$project_b" || fail "legacy fixture cleanup failed"
[ ! -e "$mount_b" ] || fail "legacy fixture mount was retained"
docker inspect "$project_b-app" >/dev/null 2>&1 && fail "legacy fixture container was retained"
docker network inspect "$project_b-testnet" >/dev/null 2>&1 && fail "legacy fixture network was retained"
inventory 'after legacy cleanup' "$project_b" "$mount_b"
"$CLEANUP" "$mount_b" "$project_b" || fail "legacy fixture cleanup is not idempotent"

echo "Real-Docker cleanup integration checks passed."
