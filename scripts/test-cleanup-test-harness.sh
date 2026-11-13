#!/usr/bin/env sh
# Regression checks for cleanup-test-harness.sh using a stateful Docker mock.
# These tests never call a real Docker daemon and never touch the normal mount.
set -eu

SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
TEST_DIR=$(mktemp -d)
TEST_SHELL_BIN=${TEST_SHELL_BIN:-${TEST_SHELL:-sh}}
TEST_SHELL_ARG=${TEST_SHELL_ARG:-}
run_test_shell() {
  if [ -n "$TEST_SHELL_ARG" ]; then "$TEST_SHELL_BIN" "$TEST_SHELL_ARG" "$@"; else "$TEST_SHELL_BIN" "$@"; fi
}

SCENARIO_INDEX=0
SCENARIO_NAME=
CURRENT_LOG=
CLEANUP_RC=0
PROJECT=
MOUNT=
MOCK_STATE=
MOCK_MOUNT=
HARNESS_CALLS="$TEST_DIR/calls"
export HARNESS_CALLS

cleanup_fixtures() {
  rc=$?
  if [ -f "$TEST_DIR/mounts" ]; then
    while IFS= read -r fixture; do
      [ -n "$fixture" ] || continue
      case "$fixture" in
        /tmp/dnsmasq-webui-smoke.*) rm -rf -- "$fixture" ;;
      esac
    done < "$TEST_DIR/mounts"
  fi
  rm -rf "$TEST_DIR"
  exit "$rc"
}
trap cleanup_fixtures 0
trap 'exit 1' HUP INT TERM

mkdir "$TEST_DIR/bin"
cat > "$TEST_DIR/bin/docker" <<'MOCK'
#!/bin/sh
printf '%s\n' "$*" >> "$HARNESS_CALLS"
if [ "${MOCK_DOCKER_DOWN:-false}" = true ]; then
  echo 'Cannot connect to the Docker daemon at unix:///var/run/docker.sock. Is the docker daemon running?' >&2
  exit 1
fi
state=${MOCK_STATE:?}
case "$1" in
  info)
    exit 0
    ;;
  ps)
    filter=
    for arg in "$@"; do
      case "$arg" in
        label=com.docker.compose.project=*) filter=${arg#label=com.docker.compose.project=} ;;
      esac
    done
    [ -n "$filter" ] || { echo 'mock docker ps requires a project label filter' >&2; exit 97; }
    for dir in "$state"/containers/*; do
      [ -d "$dir" ] || continue
      [ "$(cat "$dir/project")" = "$filter" ] && cat "$dir/short"
    done
    exit 0
    ;;
  inspect)
    [ "$#" -eq 2 ] || { echo "mock docker inspect arguments: $*" >&2; exit 97; }
    id=$2
    dir=
    for candidate in "$state"/containers/*; do
      [ -d "$candidate" ] || continue
      if [ "$(cat "$candidate/id")" = "$id" ] || [ "$(cat "$candidate/short")" = "$id" ]; then
        dir=$candidate
        break
      fi
    done
    if [ -z "$dir" ]; then
      echo "Error: No such object: $id" >&2
      exit 1
    fi
    if [ -f "$dir/inspect-fail" ]; then
      echo 'Error response from daemon: permission denied' >&2
      exit 1
    fi
    cat "$dir/inspect.json"
    ;;
  rm)
    shift
    for arg in "$@"; do
      case "$arg" in
        -*) continue ;;
      esac
      dir=
      for candidate in "$state"/containers/*; do
        [ -d "$candidate" ] || continue
        if [ "$(cat "$candidate/id")" = "$arg" ] || [ "$(cat "$candidate/short")" = "$arg" ]; then
          dir=$candidate
          break
        fi
      done
      if [ -z "$dir" ]; then
        echo "Error: No such container: $arg" >&2
        exit 1
      fi
      if [ -f "$dir/remove-fail" ]; then
        echo 'Error response from daemon: container is pinned' >&2
        exit 1
      fi
      full_id=$(cat "$dir/id")
      rm -rf "$dir"
      for network_file in "$state"/networks/*.json; do
        [ -f "$network_file" ] || continue
        jq --arg id "$full_id" '.[0].Containers |= del(.[$id])' "$network_file" > "$network_file.tmp" &&
          mv "$network_file.tmp" "$network_file"
      done
    done
    ;;
  network)
    [ "$#" -ge 3 ] || { echo "mock docker network arguments: $*" >&2; exit 97; }
    sub=$2
    name=$3
    case "$sub" in
      inspect)
        if [ -f "$state/networks/$name.inspect-fail" ]; then
          echo 'Error response from daemon: permission denied' >&2
          exit 1
        fi
        if [ -f "$state/networks/$name.json" ]; then
          cat "$state/networks/$name.json"
        else
          echo "Error: No such network: $name" >&2
          exit 1
        fi
        ;;
      rm)
        if [ -f "$state/networks/$name.rm-fail" ]; then
          echo 'Error response from daemon: network has active endpoints' >&2
          exit 1
        fi
        if [ -f "$state/networks/$name.json" ]; then
          rm -f "$state/networks/$name.json"
        else
          echo "Error: No such network: $name" >&2
          exit 1
        fi
        ;;
      *)
        echo "unexpected docker network subcommand: $sub" >&2
        exit 97
        ;;
    esac
    ;;
  image)
    [ "$#" -ge 3 ] || { echo "mock docker image arguments: $*" >&2; exit 97; }
    sub=$2
    tag=$3
    file="$state/images/$tag.json"
    case "$sub" in
      inspect)
        if [ -f "$state/images/$tag.inspect-fail" ]; then
          echo 'Error response from daemon: permission denied' >&2
          exit 1
        fi
        if [ -f "$file" ]; then
          cat "$file"
        else
          echo "Error: No such image: $tag" >&2
          exit 1
        fi
        ;;
      rm)
        if [ -f "$state/images/$tag.rm-fail" ]; then
          echo 'Error response from daemon: conflict' >&2
          exit 1
        fi
        if [ -f "$file" ]; then
          rm -f "$file"
        else
          echo "Error: No such image: $tag" >&2
          exit 1
        fi
        ;;
      *)
        echo "unexpected docker image subcommand: $sub" >&2
        exit 97
        ;;
    esac
    ;;
  run)
    if [ "${MOCK_RUN_FAIL:-false}" = true ]; then
      echo 'mock cleanup container failure' >&2
      exit 1
    fi
    find "${MOCK_MOUNT:?}" -mindepth 1 -depth -delete
    ;;
  *)
    echo "unexpected docker call: $*" >&2
    exit 97
    ;;
esac
MOCK
chmod +x "$TEST_DIR/bin/docker"
PATH="$TEST_DIR/bin:$PATH"
export PATH

fail_test() {
  cat "$CURRENT_LOG" >&2 2>/dev/null || true
  echo "FAIL: $SCENARIO_NAME: $*" >&2
  exit 1
}

begin() {
  SCENARIO_INDEX=$((SCENARIO_INDEX + 1))
  SCENARIO_NAME=$1
  CURRENT_LOG="$TEST_DIR/scenario-$SCENARIO_INDEX.log"
  MOCK_DOCKER_DOWN=false
  MOCK_RUN_FAIL=false
  export MOCK_DOCKER_DOWN MOCK_RUN_FAIL
}

new_state() {
  MOCK_STATE="$TEST_DIR/state"
  rm -rf "$MOCK_STATE"
  mkdir -p "$MOCK_STATE/containers" "$MOCK_STATE/networks" "$MOCK_STATE/images"
  export MOCK_STATE
  : > "$HARNESS_CALLS"
}

new_mount() {
  MOUNT=$(mktemp -d /tmp/dnsmasq-webui-smoke.XXXXXX)
  printf '%s\n' "$MOUNT" >> "$TEST_DIR/mounts"
  MOCK_MOUNT=$MOUNT
  export MOCK_MOUNT
}

new_project() {
  PROJECT="dnsmasq-webui-smoke-$$$SCENARIO_INDEX"
}

new_labels() {
  jq -cn --arg project "$1" --arg mount "$2" '{
    "io.dnsmasq-webui.harness": "smoke",
    "io.dnsmasq-webui.project": $project,
    "io.dnsmasq-webui.mount": $mount
  }'
}

add_container() {
  id=$1
  container_project=$2
  source=$3
  name=${4:-$id}
  extra=${5:-'{}'}
  mkdir -p "$MOCK_STATE/containers/$id"
  full_id=$(printf '%s' "$id" | sha256sum | cut -d' ' -f1)
  short_id=$(printf '%s' "$full_id" | cut -c1-12)
  printf '%s\n' "$full_id" > "$MOCK_STATE/containers/$id/id"
  printf '%s\n' "$short_id" > "$MOCK_STATE/containers/$id/short"
  printf '%s\n' "$container_project" > "$MOCK_STATE/containers/$id/project"
  jq -n \
    --arg id "$full_id" \
    --arg name "/$name" \
    --arg project "$container_project" \
    --arg source "$source" \
    --argjson extra "$extra" '
      [{
        Id: $id,
        Name: $name,
        Config: {
          Labels: ({
            "com.docker.compose.project": $project,
            "com.docker.compose.service": "app"
          } + $extra)
        },
        Mounts: (if $source == "" then [] else [
          {Type: "bind", Source: $source, Destination: "/data"}
        ] end)
      }]' > "$MOCK_STATE/containers/$id/inspect.json"
}

add_network() {
  name=$1
  network_project=$2
  labels=${3:-'{}'}
  containers=${4:-'{}'}
  containers_full='{}'
  endpoint_keys=$(printf '%s' "$containers" | jq -r 'keys[]')
  for endpoint_key in $endpoint_keys; do
    if [ ! -f "$MOCK_STATE/containers/$endpoint_key/id" ]; then
      echo "test fixture network endpoint has no container: $endpoint_key" >&2
      exit 1
    fi
    endpoint_id=$(cat "$MOCK_STATE/containers/$endpoint_key/id")
    endpoint_value=$(printf '%s' "$containers" | jq -c --arg key "$endpoint_key" '.[$key]')
    containers_full=$(printf '%s' "$containers_full" | jq -c \
      --arg key "$endpoint_id" --argjson value "$endpoint_value" '. + {($key): $value}')
  done
  jq -n \
    --arg name "$name" \
    --arg id "network-$name" \
    --arg project "$network_project" \
    --argjson labels "$labels" \
    --argjson containers "$containers_full" '
      [{
        Name: $name,
        Id: $id,
        Driver: "bridge",
        Labels: $labels,
        Containers: $containers
      }]' > "$MOCK_STATE/networks/$name.json"
}

add_image() {
  tag=$1
  image_project=$2
  extra=${3:-'{}'}
  jq -n \
    --arg tag "$tag" \
    --arg project "$image_project" \
    --argjson extra "$extra" '
      [{
        Id: ("sha256:" + $tag),
        RepoTags: [$tag],
        Config: {
          Labels: ({
            "com.docker.compose.project": $project,
            "com.docker.compose.service": "app"
          } + $extra)
        }
      }]' > "$MOCK_STATE/images/$tag.json"
}

run_cleanup() {
  if run_test_shell "$SCRIPT_DIR/cleanup-test-harness.sh" "$1" "$2" > "$CURRENT_LOG" 2>&1; then
    CLEANUP_RC=0
  else
    CLEANUP_RC=$?
  fi
}

expect_success() {
  [ "$CLEANUP_RC" -eq 0 ] || fail_test "cleanup failed with exit $CLEANUP_RC"
}

expect_failure() {
  [ "$CLEANUP_RC" -ne 0 ] || fail_test "cleanup unexpectedly succeeded"
}

require_present() {
  [ -e "$1" ] || fail_test "expected $1 to remain"
}

require_absent() {
  [ ! -e "$1" ] || fail_test "expected $1 to be removed"
}

image_file() {
  printf '%s/images/%s.json' "$MOCK_STATE" "$1"
}

begin 'missing mount still removes owned Docker resources'
new_mount
new_project
new_state
printf 'retained data\n' > "$MOUNT/data"
add_container c-app "$PROJECT" "$MOUNT" app
add_container c-client "$PROJECT" "" client
add_network "$PROJECT-testnet" "$PROJECT" "$(new_labels "$PROJECT" "$MOUNT")" \
  '{"c-app":{"Name":"c-app","EndpointID":"endpoint-c-app"},"c-client":{"Name":"c-client","EndpointID":"endpoint-c-client"}}'
add_image "$PROJECT-app" "$PROJECT"
fixture_short=$(cat "$MOCK_STATE/containers/c-app/short")
fixture_full=$(cat "$MOCK_STATE/containers/c-app/id")
[ "${#fixture_short}" -lt "${#fixture_full}" ] ||
  fail_test 'fixture does not model short ps and full inspect container IDs'
jq -e --arg id "$fixture_full" 'any(.[0].Containers | keys[]; . == $id)' \
  "$MOCK_STATE/networks/$PROJECT-testnet.json" >/dev/null ||
  fail_test 'fixture network endpoint does not use the full container ID'
rm -rf "$MOUNT"
run_cleanup "$MOUNT" "$PROJECT"
expect_success
require_absent "$MOCK_STATE/containers/c-app"
require_absent "$MOCK_STATE/containers/c-client"
require_absent "$MOCK_STATE/networks/$PROJECT-testnet.json"
require_absent "$(image_file "$PROJECT-app")"
grep -Fq "image rm $PROJECT-app" "$HARNESS_CALLS" || fail_test 'verified project image tag was not removed by tag'
if grep -Eq '(^| )prune( |$)' "$HARNESS_CALLS"; then fail_test 'cleanup used a prune command'; fi
if grep -Eq '^image rm +-f ' "$HARNESS_CALLS"; then fail_test 'cleanup force-removed an image'; fi
if grep -q '^run ' "$HARNESS_CALLS"; then fail_test 'filesystem cleanup ran for an absent mount'; fi

begin 'missing Compose metadata does not block cleanup'
new_mount
new_project
new_state
printf 'retained data\n' > "$MOUNT/data"
add_container c-app "$PROJECT" "$MOUNT"
add_network "$PROJECT-testnet" "$PROJECT" "$(new_labels "$PROJECT" "$MOUNT")" \
  '{"c-app":{"Name":"c-app","EndpointID":"endpoint-c-app"}}'
add_image "$PROJECT-app" "$PROJECT"
run_cleanup "$MOUNT" "$PROJECT"
expect_success
require_absent "$MOUNT"
require_absent "$MOCK_STATE/containers/c-app"
require_absent "$MOCK_STATE/networks/$PROJECT-testnet.json"
require_absent "$(image_file "$PROJECT-app")"
grep -q '^run ' "$HARNESS_CALLS" || fail_test 'filesystem cleanup did not run'
if grep -q '^compose ' "$HARNESS_CALLS"; then fail_test 'cleanup invoked Compose instead of verified Docker resources'; fi

begin 'malformed Compose metadata is ignored'
new_mount
new_project
new_state
printf 'retained data\n' > "$MOUNT/data"
printf '{not json\n' > "$MOUNT/compose.smoke.json"
add_container c-app "$PROJECT" "$MOUNT"
add_network "$PROJECT-testnet" "$PROJECT" "$(new_labels "$PROJECT" "$MOUNT")" \
  '{"c-app":{"Name":"c-app","EndpointID":"endpoint-c-app"}}'
add_image "$PROJECT-app" "$PROJECT"
run_cleanup "$MOUNT" "$PROJECT"
expect_success
require_absent "$MOUNT"
require_absent "$MOCK_STATE/containers/c-app"
require_absent "$MOCK_STATE/networks/$PROJECT-testnet.json"
require_absent "$(image_file "$PROJECT-app")"
grep -Fq 'malformed Compose metadata' "$CURRENT_LOG" || fail_test 'malformed Compose metadata was not reported'

begin 'mismatched Compose metadata cannot broaden cleanup scope'
new_mount
new_project
new_state
foreign_project="${PROJECT}9"
printf 'retained data\n' > "$MOUNT/data"
printf '{"name":"%s"}\n' "$foreign_project" > "$MOUNT/compose.smoke.json"
add_container c-app "$PROJECT" "$MOUNT"
add_network "$PROJECT-testnet" "$PROJECT" "$(new_labels "$PROJECT" "$MOUNT")" \
  '{"c-app":{"Name":"c-app","EndpointID":"endpoint-c-app"}}'
add_image "$PROJECT-app" "$PROJECT"
add_container foreign-app "$foreign_project" ""
add_network "$foreign_project-testnet" "$foreign_project" '{}' \
  '{"foreign-app":{"Name":"foreign-app","EndpointID":"endpoint-foreign"}}'
add_image "$foreign_project-app" "$foreign_project"
run_cleanup "$MOUNT" "$PROJECT"
expect_success
require_absent "$MOUNT"
require_absent "$MOCK_STATE/containers/c-app"
require_absent "$MOCK_STATE/networks/$PROJECT-testnet.json"
require_absent "$(image_file "$PROJECT-app")"
require_present "$MOCK_STATE/containers/foreign-app"
require_present "$MOCK_STATE/networks/$foreign_project-testnet.json"
require_present "$(image_file "$foreign_project-app")"
grep -Fq 'mismatched Compose metadata' "$CURRENT_LOG" || fail_test 'mismatched Compose metadata was not reported'
if grep -q '^compose ' "$HARNESS_CALLS"; then fail_test 'cleanup invoked Compose instead of verified Docker resources'; fi

begin 'legacy resources are accepted from project, mount and derived network evidence'
new_mount
new_project
new_state
printf 'retained data\n' > "$MOUNT/data"
add_container c-app "$PROJECT" "$MOUNT"
add_container c-client "$PROJECT" ""
add_network "$PROJECT-testnet" "$PROJECT" '{}' \
  '{"c-app":{"Name":"c-app","EndpointID":"endpoint-c-app"},"c-client":{"Name":"c-client","EndpointID":"endpoint-c-client"}}'
add_image "$PROJECT-app" "$PROJECT"
run_cleanup "$MOUNT" "$PROJECT"
expect_success
require_absent "$MOUNT"
require_absent "$MOCK_STATE/containers/c-app"
require_absent "$MOCK_STATE/containers/c-client"
require_absent "$MOCK_STATE/networks/$PROJECT-testnet.json"
require_absent "$(image_file "$PROJECT-app")"

begin 'invalid mount and project arguments are rejected without Docker calls'
new_state
target="$TEST_DIR/symlink-target"
mkdir "$target"
symlink="/tmp/dnsmasq-webui-smoke.link-$$"
ln -s "$target" "$symlink"
printf '%s\n' "$symlink" >> "$TEST_DIR/mounts"
plain_file="/tmp/dnsmasq-webui-smoke.file-$$"
: > "$plain_file"
printf '%s\n' "$plain_file" >> "$TEST_DIR/mounts"
new_project
reject_case() {
  if run_test_shell "$SCRIPT_DIR/cleanup-test-harness.sh" "$1" "$2" > "$CURRENT_LOG" 2>&1; then
    fail_test "accepted invalid cleanup target: $1 $2"
  fi
}
reject_case "$TEST_DIR/not-disposable" "$PROJECT"
reject_case "/tmp/Dnsmasq-webui-smoke.$$" "$PROJECT"
reject_case "/tmp/dnsmasq-webui-smoke.good/../escape" "$PROJECT"
reject_case "/tmp/dnsmasq-webui-smoke.good/child" "$PROJECT"
reject_case "/tmp/dnsmasq-webui-smoke.good/" "$PROJECT"
reject_case "/tmp/dnsmasq-webui-smoke.." "$PROJECT"
reject_case "$symlink" "$PROJECT"
reject_case "$plain_file" "$PROJECT"
reject_case "/tmp/dnsmasq-webui-smoke.good" "dnsmasq-webui-smoke-12a"
reject_case "/tmp/dnsmasq-webui-smoke.good" "dnsmasq-webui-smoke-"
reject_case "/tmp/dnsmasq-webui-smoke.good" "other-project-123"
reject_case "/tmp/dnsmasq-webui-smoke.good" "dnsmasq-webui-smoke-12-3"
[ ! -s "$HARNESS_CALLS" ] || fail_test 'Docker was called for an invalid target'

begin 'Docker daemon failure is not treated as absent resources'
new_mount
new_project
new_state
printf 'retained data\n' > "$MOUNT/data"
add_container c-app "$PROJECT" "$MOUNT"
add_network "$PROJECT-testnet" "$PROJECT" "$(new_labels "$PROJECT" "$MOUNT")" \
  '{"c-app":{"Name":"c-app","EndpointID":"endpoint-c-app"}}'
MOCK_DOCKER_DOWN=true
export MOCK_DOCKER_DOWN
run_cleanup "$MOUNT" "$PROJECT"
expect_failure
require_present "$MOUNT/data"
require_present "$MOCK_STATE/containers/c-app"
require_present "$MOCK_STATE/networks/$PROJECT-testnet.json"
grep -Fq 'Docker daemon is unavailable' "$CURRENT_LOG" || fail_test 'Docker daemon failure was not reported'
if grep -q '^rm ' "$HARNESS_CALLS"; then fail_test 'cleanup mutated resources after a Docker daemon failure'; fi

begin 'container inspect failure aborts before mutation'
new_mount
new_project
new_state
printf 'retained data\n' > "$MOUNT/data"
add_container c-app "$PROJECT" "$MOUNT"
: > "$MOCK_STATE/containers/c-app/inspect-fail"
run_cleanup "$MOUNT" "$PROJECT"
expect_failure
require_present "$MOUNT/data"
require_present "$MOCK_STATE/containers/c-app"
grep -Fq 'cannot inspect container' "$CURRENT_LOG" || fail_test 'container inspect failure was not reported'
if grep -q '^rm ' "$HARNESS_CALLS"; then fail_test 'cleanup mutated resources after a container inspect failure'; fi

begin 'network inspect failure aborts before mutation'
new_mount
new_project
new_state
printf 'retained data\n' > "$MOUNT/data"
add_container c-app "$PROJECT" "$MOUNT"
add_network "$PROJECT-testnet" "$PROJECT" "$(new_labels "$PROJECT" "$MOUNT")" \
  '{"c-app":{"Name":"c-app","EndpointID":"endpoint-c-app"}}'
: > "$MOCK_STATE/networks/$PROJECT-testnet.inspect-fail"
run_cleanup "$MOUNT" "$PROJECT"
expect_failure
require_present "$MOUNT/data"
require_present "$MOCK_STATE/containers/c-app"
require_present "$MOCK_STATE/networks/$PROJECT-testnet.json"
grep -Fq 'cannot inspect network' "$CURRENT_LOG" || fail_test 'network inspect failure was not reported'
if grep -q '^rm ' "$HARNESS_CALLS"; then fail_test 'cleanup mutated resources after a network inspect failure'; fi

begin 'image inspect failure aborts before mutation'
new_mount
new_project
new_state
printf 'retained data\n' > "$MOUNT/data"
add_container c-app "$PROJECT" "$MOUNT"
add_network "$PROJECT-testnet" "$PROJECT" "$(new_labels "$PROJECT" "$MOUNT")" \
  '{"c-app":{"Name":"c-app","EndpointID":"endpoint-c-app"}}'
add_image "$PROJECT-app" "$PROJECT"
: > "$MOCK_STATE/images/$PROJECT-app.inspect-fail"
run_cleanup "$MOUNT" "$PROJECT"
expect_failure
require_present "$MOUNT/data"
require_present "$MOCK_STATE/containers/c-app"
require_present "$MOCK_STATE/networks/$PROJECT-testnet.json"
grep -Fq 'cannot inspect image' "$CURRENT_LOG" || fail_test 'image inspect failure was not reported'
if grep -q '^rm ' "$HARNESS_CALLS"; then fail_test 'cleanup mutated resources after an image inspect failure'; fi

begin 'foreign network endpoints prevent network removal'
new_mount
new_project
new_state
foreign_project="${PROJECT}8"
printf 'retained data\n' > "$MOUNT/data"
add_container c-app "$PROJECT" "$MOUNT"
add_container foreign-app "$foreign_project" ""
add_network "$PROJECT-testnet" "$PROJECT" "$(new_labels "$PROJECT" "$MOUNT")" \
  '{"c-app":{"Name":"c-app","EndpointID":"endpoint-c-app"},"foreign-app":{"Name":"foreign-app","EndpointID":"endpoint-foreign"}}'
add_image "$PROJECT-app" "$PROJECT"
run_cleanup "$MOUNT" "$PROJECT"
expect_failure
require_present "$MOUNT/data"
require_absent "$MOCK_STATE/containers/c-app"
require_present "$MOCK_STATE/containers/foreign-app"
require_present "$MOCK_STATE/networks/$PROJECT-testnet.json"
grep -Fq 'foreign endpoint' "$CURRENT_LOG" || fail_test 'foreign endpoint was not reported'
grep -Fq "network rm $PROJECT-testnet" "$HARNESS_CALLS" && fail_test 'network was removed with a foreign endpoint'

begin 'partial network failure can be retried without deleting unrelated resources'
new_mount
new_project
new_state
printf 'retained data\n' > "$MOUNT/data"
add_container c-app "$PROJECT" "$MOUNT"
add_network "$PROJECT-testnet" "$PROJECT" "$(new_labels "$PROJECT" "$MOUNT")" \
  '{"c-app":{"Name":"c-app","EndpointID":"endpoint-c-app"}}'
add_image "$PROJECT-app" "$PROJECT"
: > "$MOCK_STATE/networks/$PROJECT-testnet.rm-fail"
run_cleanup "$MOUNT" "$PROJECT"
expect_failure
require_present "$MOUNT/data"
require_absent "$MOCK_STATE/containers/c-app"
require_present "$MOCK_STATE/networks/$PROJECT-testnet.json"
grep -Fq 'cleanup is incomplete' "$CURRENT_LOG" || fail_test 'incomplete cleanup was not reported'
rm -f "$MOCK_STATE/networks/$PROJECT-testnet.rm-fail"
run_cleanup "$MOUNT" "$PROJECT"
expect_success
require_absent "$MOUNT"
require_absent "$MOCK_STATE/networks/$PROJECT-testnet.json"
: > "$HARNESS_CALLS"
run_cleanup "$MOUNT" "$PROJECT"
expect_success
if grep -Eq '^(rm|run) |^network rm |^image rm ' "$HARNESS_CALLS"; then
  fail_test 'an already clean harness was mutated again'
fi

begin 'already absent mount and resources succeed without mutation'
new_project
new_state
MOUNT="/tmp/dnsmasq-webui-smoke.already-$$"
run_cleanup "$MOUNT" "$PROJECT"
expect_success
grep -Fq 'already absent' "$CURRENT_LOG" || fail_test 'already absent mount was not reported'
if grep -Eq '^(rm|run) |^network rm |^image rm ' "$HARNESS_CALLS"; then
  fail_test 'an already absent harness was mutated'
fi

begin 'unrelated projects, images and the normal mount are preserved'
new_mount
new_project
new_state
foreign_project="${PROJECT}7"
printf 'retained data\n' > "$MOUNT/data"
add_container c-app "$PROJECT" "$MOUNT"
add_network "$PROJECT-testnet" "$PROJECT" "$(new_labels "$PROJECT" "$MOUNT")" \
  '{"c-app":{"Name":"c-app","EndpointID":"endpoint-c-app"}}'
add_image "$PROJECT-app" "$PROJECT"
add_container foreign-app "$foreign_project" ""
add_network "$foreign_project-testnet" "$foreign_project" '{}' \
  '{"foreign-app":{"Name":"foreign-app","EndpointID":"endpoint-foreign"}}'
add_image "$foreign_project-app" "$foreign_project"
add_image 'unrelated:tag' 'unrelated-project'
mkdir "$TEST_DIR/testdata-mount"
printf 'normal mount\n' > "$TEST_DIR/testdata-mount/keep"
run_cleanup "$MOUNT" "$PROJECT"
expect_success
require_absent "$MOUNT"
require_absent "$MOCK_STATE/containers/c-app"
require_absent "$MOCK_STATE/networks/$PROJECT-testnet.json"
require_absent "$(image_file "$PROJECT-app")"
require_present "$MOCK_STATE/containers/foreign-app"
require_present "$MOCK_STATE/networks/$foreign_project-testnet.json"
require_present "$(image_file "$foreign_project-app")"
require_present "$(image_file 'unrelated:tag')"
require_present "$TEST_DIR/testdata-mount/keep"
if grep -Fq "$foreign_project" "$HARNESS_CALLS"; then fail_test 'cleanup addressed an unrelated project'; fi
if grep -Fq 'unrelated:tag' "$HARNESS_CALLS"; then fail_test 'cleanup addressed an unrelated image tag'; fi

begin 'mismatched container ownership is refused'
new_mount
new_project
new_state
printf 'retained data\n' > "$MOUNT/data"
add_container c-app "$PROJECT" "/tmp/dnsmasq-webui-smoke.other-$$"
add_network "$PROJECT-testnet" "$PROJECT" "$(new_labels "$PROJECT" "$MOUNT")" \
  '{"c-app":{"Name":"c-app","EndpointID":"endpoint-c-app"}}'
run_cleanup "$MOUNT" "$PROJECT"
expect_failure
require_present "$MOUNT/data"
require_present "$MOCK_STATE/containers/c-app"
require_present "$MOCK_STATE/networks/$PROJECT-testnet.json"
grep -Fq 'refusing to remove container' "$CURRENT_LOG" || fail_test 'mismatched container ownership was not reported'
if grep -q '^rm ' "$HARNESS_CALLS"; then fail_test 'cleanup removed a container with mismatched ownership'; fi

begin 'image tag with foreign ownership labels is preserved'
new_mount
new_project
new_state
printf 'retained data\n' > "$MOUNT/data"
add_container c-app "$PROJECT" "$MOUNT"
add_network "$PROJECT-testnet" "$PROJECT" "$(new_labels "$PROJECT" "$MOUNT")" \
  '{"c-app":{"Name":"c-app","EndpointID":"endpoint-c-app"}}'
add_image "$PROJECT-app" "$PROJECT" "$(printf '{"com.docker.compose.project":"%s"}' "${PROJECT}6")"
run_cleanup "$MOUNT" "$PROJECT"
expect_failure
require_present "$MOUNT/data"
require_absent "$MOCK_STATE/containers/c-app"
require_absent "$MOCK_STATE/networks/$PROJECT-testnet.json"
require_present "$(image_file "$PROJECT-app")"
grep -Fq 'refusing to remove image' "$CURRENT_LOG" || fail_test 'foreign image ownership was not reported'

image_label_conflict_case() {
  conflict_field=$1
  conflict_labels=$2
  conflict_message=$3
  begin "image with contradictory $conflict_field label is preserved"
  new_mount
  new_project
  new_state
  printf 'retained data\n' > "$MOUNT/data"
  add_container c-app "$PROJECT" "$MOUNT"
  add_network "$PROJECT-testnet" "$PROJECT" "$(new_labels "$PROJECT" "$MOUNT")" \
    '{"c-app":{"Name":"c-app","EndpointID":"endpoint-c-app"}}'
  add_image "$PROJECT-app" "$PROJECT" "$conflict_labels"
  run_cleanup "$MOUNT" "$PROJECT"
  expect_failure
  require_present "$MOUNT/data"
  require_present "$(image_file "$PROJECT-app")"
  grep -Fq "$conflict_message" "$CURRENT_LOG" || fail_test "contradictory $conflict_field label was not reported"
}

image_label_conflict_case harness '{"io.dnsmasq-webui.harness":"other-harness"}' 'harness label is'
image_label_conflict_case project "$(printf '{"io.dnsmasq-webui.project":"%s"}' "${PROJECT}5")" 'ownership project label is'
image_label_conflict_case mount '{"io.dnsmasq-webui.mount":"/tmp/dnsmasq-webui-smoke.foreign"}' 'ownership mount label is'

begin 'network with mismatched ownership labels is preserved'
new_mount
new_project
new_state
printf 'retained data\n' > "$MOUNT/data"
add_container c-app "$PROJECT" "$MOUNT"
add_network "$PROJECT-testnet" "$PROJECT" \
  "$(printf '{"io.dnsmasq-webui.harness":"smoke","io.dnsmasq-webui.project":"%s","io.dnsmasq-webui.mount":"/tmp/dnsmasq-webui-smoke.foreign"}' "${PROJECT}4")" \
  '{"c-app":{"Name":"c-app","EndpointID":"endpoint-c-app"}}'
add_image "$PROJECT-app" "$PROJECT"
run_cleanup "$MOUNT" "$PROJECT"
expect_failure
require_present "$MOUNT/data"
require_absent "$MOCK_STATE/containers/c-app"
require_present "$MOCK_STATE/networks/$PROJECT-testnet.json"
grep -Fq 'harness ownership labels do not match' "$CURRENT_LOG" || fail_test 'network ownership label mismatch was not reported'
if grep -Fq "network rm $PROJECT-testnet" "$HARNESS_CALLS"; then fail_test 'network with mismatched labels was removed'; fi

begin 'legacy network can be retried after its containers are gone'
new_mount
new_project
new_state
printf 'retained data\n' > "$MOUNT/data"
add_network "$PROJECT-testnet" "$PROJECT" '{}' '{}'
run_cleanup "$MOUNT" "$PROJECT"
expect_success
require_absent "$MOUNT"
require_absent "$MOCK_STATE/networks/$PROJECT-testnet.json"

begin 'filesystem cleanup failure keeps the mount'
new_mount
new_project
new_state
printf 'retained data\n' > "$MOUNT/data"
MOCK_RUN_FAIL=true
export MOCK_RUN_FAIL
run_cleanup "$MOUNT" "$PROJECT"
expect_failure
require_present "$MOUNT/data"
grep -Fq 'could not remove disposable mount contents' "$CURRENT_LOG" || fail_test 'filesystem cleanup failure was not reported'

printf 'isolated harness cleanup checks passed (%s scenarios)\n' "$SCENARIO_INDEX"
