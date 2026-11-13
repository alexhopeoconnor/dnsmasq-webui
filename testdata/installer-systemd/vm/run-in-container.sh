#!/bin/sh
# Run the genuine-systemd installer acceptance test inside a disposable QEMU VM.
#
# This script is the container-side runner. It is intentionally narrow:
#   * one Debian cloud image + qcow2 overlay, no host services;
#   * user-mode networking with a single loopback SSH forward;
#   * source checkout and release archives copied over SSH, never mounted into
#     the guest;
#   * evidence copied out to /evidence.
#
# Required mounts:
#   /cache    read-only  base qcow2 + SHA512SUMS.trixie
#   /src      read-only  repository checkout
#   /inputs   read-only  candidate.zip and previous.zip
#   /runner   read-only  this directory (testdata/installer-systemd/vm)
#   /work     writable   disposable scratch
#   /evidence writable   output directory on the host
#
# Optional environment:
#   SSH_PORT, ACCEL=auto|kvm|tcg, GUEST_CPUS, GUEST_MEM_MB, BOOT_TIMEOUT,
#   CASE, KEEP=0|1
set -eu

CACHE_DIR=/cache
SRC_DIR=/src
INPUT_DIR=/inputs
WORK_DIR=/work
EVIDENCE_DIR=/evidence
RUNNER_DIR=/runner

SSH_PORT=${SSH_PORT:-}
ACCEL=${ACCEL:-auto}
GUEST_CPUS=${GUEST_CPUS:-2}
GUEST_MEM_MB=${GUEST_MEM_MB:-2048}
BOOT_TIMEOUT=${BOOT_TIMEOUT:-1800}
CASE=${CASE:-}
KEEP=${KEEP:-0}
EVIDENCE_UID=${EVIDENCE_UID:-}
EVIDENCE_GID=${EVIDENCE_GID:-}

BASE_IMAGE="$CACHE_DIR/debian-13-genericcloud-amd64.qcow2"
CHECKSUMS="$CACHE_DIR/SHA512SUMS.trixie"
CANDIDATE_ZIP="$INPUT_DIR/candidate.zip"
PREVIOUS_ZIP="$INPUT_DIR/previous.zip"

log() {
  printf '%s %s\n' "$(date -u '+%Y-%m-%dT%H:%M:%SZ')" "$*" >&2
}

die() {
  log "error: $*"
  exit 1
}

require_file() {
  [ -f "$1" ] || die "missing required file: $1"
}

copy_early_evidence() {
  [ -d "$EVIDENCE_DIR" ] || mkdir -p "$EVIDENCE_DIR"
  [ -f "$WORK_DIR/console.log" ] && cp "$WORK_DIR/console.log" "$EVIDENCE_DIR/console.log" 2>/dev/null || true
  [ -f "$WORK_DIR/console-kvm-failed.log" ] && cp "$WORK_DIR/console-kvm-failed.log" "$EVIDENCE_DIR/" 2>/dev/null || true
  [ -f "$WORK_DIR/guest-test.log" ] && cp "$WORK_DIR/guest-test.log" "$EVIDENCE_DIR/guest-test.log" 2>/dev/null || true
  [ -f "$WORK_DIR/cloud-init-status.txt" ] && cp "$WORK_DIR/cloud-init-status.txt" "$EVIDENCE_DIR/cloud-init-status.txt" 2>/dev/null || true
  [ -f "$WORK_DIR/cloud-init-output.log" ] && cp "$WORK_DIR/cloud-init-output.log" "$EVIDENCE_DIR/cloud-init-output.log" 2>/dev/null || true
  [ -f "$WORK_DIR/cloud-init.log" ] && cp "$WORK_DIR/cloud-init.log" "$EVIDENCE_DIR/cloud-init.log" 2>/dev/null || true
}

fix_evidence_ownership() {
  [ -n "$EVIDENCE_UID" ] || return 0
  # Only the mounted evidence tree is chowned; source, cache and work mounts
  # keep their existing ownership and modes.
  find "$EVIDENCE_DIR" -mindepth 1 -exec chown "$EVIDENCE_UID:$EVIDENCE_GID" {} +
}

cleanup() {
  status=$?
  set +e
  copy_early_evidence
  fix_evidence_ownership
  if [ -n "${QEMU_PID:-}" ] && kill -0 "$QEMU_PID" 2>/dev/null; then
    kill "$QEMU_PID" 2>/dev/null || true
    sleep 2
    kill -KILL "$QEMU_PID" 2>/dev/null || true
  fi
  if [ "$KEEP" = 1 ]; then
    log "keeping work directory contents"
  else
    rm -f "$WORK_DIR/disk.qcow2" "$WORK_DIR/seed.iso" "$WORK_DIR/source.tgz" \
      "$WORK_DIR/candidate.zip" "$WORK_DIR/previous.zip" "$WORK_DIR/evidence.tgz"
    rm -rf "$WORK_DIR/ssh"
  fi
  exit "$status"
}
trap cleanup 0 HUP INT TERM

require_file "$BASE_IMAGE"
require_file "$CHECKSUMS"
require_file "$CANDIDATE_ZIP"
require_file "$PREVIOUS_ZIP"
require_file "$SRC_DIR/scripts/install.sh"
require_file "$SRC_DIR/scripts/test-install-systemd.sh"
[ -d "$SRC_DIR/testdata/installer-systemd" ] || die "missing fixture directory"

if [ -n "$EVIDENCE_UID" ] || [ -n "$EVIDENCE_GID" ]; then
  case "$EVIDENCE_UID" in ''|*[!0-9]*) die "EVIDENCE_UID must be numeric when supplied" ;; esac
  case "$EVIDENCE_GID" in ''|*[!0-9]*) die "EVIDENCE_GID must be numeric when supplied" ;; esac
fi

mkdir -p "$WORK_DIR" "$EVIDENCE_DIR"
rm -f "$WORK_DIR/console.log" "$WORK_DIR/guest-test.log" "$WORK_DIR/qemu.pid"

log "verifying Debian 13 base image checksum"
( cd "$CACHE_DIR" && grep 'debian-13-genericcloud-amd64.qcow2' "$CHECKSUMS" | sha512sum -c - )

SSH_PORT_FILE="$WORK_DIR/ssh-port"
if [ -z "$SSH_PORT" ]; then
  SSH_PORT=$(python3 - <<'PY'
import socket
s = socket.socket()
s.bind(("127.0.0.1", 0))
print(s.getsockname()[1])
s.close()
PY
)
fi
printf '%s\n' "$SSH_PORT" > "$SSH_PORT_FILE"
log "guest SSH will be forwarded to 127.0.0.1:$SSH_PORT only"

mkdir -p "$WORK_DIR/ssh"
if [ ! -f "$WORK_DIR/ssh/id_ed25519" ]; then
  ssh-keygen -q -t ed25519 -N '' -f "$WORK_DIR/ssh/id_ed25519"
fi
PUBKEY=$(cat "$WORK_DIR/ssh/id_ed25519.pub")

cat > "$WORK_DIR/meta-data" <<EOF
instance-id: dnsmasq-webui-acceptance-$(date +%s)
local-hostname: dnsmasq-webui-acceptance
EOF

cat > "$WORK_DIR/user-data" <<EOF
#cloud-config
hostname: dnsmasq-webui-acceptance
manage_etc_hosts: true
ssh_pwauth: false
users:
  - default
  - name: test
    sudo: ALL=(ALL) NOPASSWD:ALL
    groups: [sudo]
    shell: /bin/bash
    lock_passwd: true
    ssh_authorized_keys:
      - $PUBKEY
package_update: true
package_upgrade: false
packages:
  - openssh-server
  - curl
  - jq
  - unzip
  - dnsmasq
  # Debian 13 dropped the transitional dnsutils name; dig is in bind9-dnsutils.
  - bind9-dnsutils
  - ca-certificates
  - sudo
  - python3
  - openssl
  - coreutils
  - procps
  # .NET self-contained native runtime dependencies; no invariant-globalization
  # workaround. Debian 13 package names are explicit so a missing ICU fails the
  # package transaction instead of aborting the application later.
  - libicu76
  - libssl3t64
  - zlib1g
  - libstdc++6
  - tzdata
runcmd:
  - [ systemctl, disable, --now, dnsmasq.service ]
  - [ systemctl, enable, ssh.service ]
  - [ systemctl, start, ssh.service ]
  - [ sh, -c, 'install -m 0644 /dev/null /var/lib/dnsmasq-webui-disposable-vm && echo "disposable guest ready" > /var/lib/dnsmasq-webui-disposable-vm' ]
EOF

cloud-localds "$WORK_DIR/seed.iso" "$WORK_DIR/user-data" "$WORK_DIR/meta-data"
qemu-img create -q -f qcow2 -F qcow2 -b "$BASE_IMAGE" "$WORK_DIR/disk.qcow2" 8G

start_qemu() {
  accel_mode=$1
  if [ "$accel_mode" = kvm ]; then
    accel_args="-enable-kvm -cpu host"
  else
    accel_args="-accel tcg,thread=multi -cpu max"
  fi
  rm -f "$WORK_DIR/qemu.pid"
  # -daemonize keeps the runner simple: the QEMU PID is the only process owned
  # by this container besides SSH/scp clients.
  qemu-system-x86_64 \
    -name dnsmasq-webui-systemd-acceptance \
    -machine q35 \
    $accel_args \
    -rtc base=utc,clock=host \
    -m "$GUEST_MEM_MB" \
    -smp "$GUEST_CPUS" \
    -object rng-random,filename=/dev/urandom,id=rng0 \
    -device virtio-rng-pci,rng=rng0 \
    -drive "file=$WORK_DIR/disk.qcow2,if=virtio,format=qcow2,cache=writeback" \
    -drive "file=$WORK_DIR/seed.iso,if=virtio,format=raw,readonly=on" \
    -netdev "user,id=net0,hostfwd=tcp:127.0.0.1:$SSH_PORT-:22" \
    -device virtio-net-pci,netdev=net0 \
    -display none \
    -serial "file:$WORK_DIR/console.log" \
    -monitor none \
    -daemonize \
    -pidfile "$WORK_DIR/qemu.pid"
  [ -s "$WORK_DIR/qemu.pid" ] || return 1
  QEMU_PID=$(cat "$WORK_DIR/qemu.pid")
  sleep 2
  kill -0 "$QEMU_PID" 2>/dev/null || return 1
}

ACCEL_USED=""
case "$ACCEL" in
  kvm)
    [ -r /dev/kvm ] && [ -w /dev/kvm ] || die "ACCEL=kvm requested but /dev/kvm is not readable/writable"
    start_qemu kvm || die "KVM QEMU failed to start; see console log"
    ACCEL_USED=kvm
    ;;
  tcg)
    start_qemu tcg || die "TCG QEMU failed to start"
    ACCEL_USED=tcg
    ;;
  auto)
    if [ -r /dev/kvm ] && [ -w /dev/kvm ]; then
      if start_qemu kvm; then
        ACCEL_USED=kvm
      else
        log "KVM start failed; retrying with TCG"
        if [ -n "${QEMU_PID:-}" ]; then
          kill "$QEMU_PID" 2>/dev/null || true
        fi
        rm -f "$WORK_DIR/qemu.pid"
        [ -s "$WORK_DIR/console.log" ] && mv "$WORK_DIR/console.log" "$WORK_DIR/console-kvm-failed.log"
        start_qemu tcg || die "TCG QEMU failed to start"
        ACCEL_USED=tcg
      fi
    else
      start_qemu tcg || die "TCG QEMU failed to start"
      ACCEL_USED=tcg
    fi
    ;;
  *)
    die "ACCEL must be auto, kvm or tcg"
    ;;
esac
log "QEMU started with $ACCEL_USED acceleration; pid $QEMU_PID"

SSH_COMMON_OPTS="-i $WORK_DIR/ssh/id_ed25519 -o IdentitiesOnly=yes -o BatchMode=yes -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null -o LogLevel=ERROR -o ConnectTimeout=5"
SSH_OPTS="-p $SSH_PORT $SSH_COMMON_OPTS"
SCP_OPTS="-P $SSH_PORT $SSH_COMMON_OPTS"

guest_ssh() {
  # shellcheck disable=SC2086
  ssh $SSH_OPTS test@127.0.0.1 "$@"
}

log "waiting for cloud-init to finish (timeout ${BOOT_TIMEOUT}s)"
deadline=$(( $(date +%s) + BOOT_TIMEOUT ))
ready=0
while [ "$(date +%s)" -lt "$deadline" ]; do
  if guest_ssh 'test -f /var/lib/dnsmasq-webui-disposable-vm' >/dev/null 2>&1; then
    ready=1
    break
  fi
  if [ -n "${QEMU_PID:-}" ] && ! kill -0 "$QEMU_PID" 2>/dev/null; then
    [ -f "$WORK_DIR/console.log" ] && tail -n 80 "$WORK_DIR/console.log" >&2
    die "QEMU exited before the guest became ready"
  fi
  sleep 5
done
[ "$ready" = 1 ] || die "guest did not become ready within ${BOOT_TIMEOUT}s"
log "guest is ready"

collect_cloud_init_logs() {
  guest_ssh 'sudo cat /var/log/cloud-init-output.log' > "$WORK_DIR/cloud-init-output.log" 2>&1 || true
  guest_ssh 'sudo cat /var/log/cloud-init.log' > "$WORK_DIR/cloud-init.log" 2>&1 || true
}

set +e
guest_ssh 'cloud-init status --wait --long' > "$WORK_DIR/cloud-init-status.txt" 2>&1
CLOUD_INIT_STATUS=$?
set -e
if [ "$CLOUD_INIT_STATUS" -ne 0 ] || ! grep -q '^status: done$' "$WORK_DIR/cloud-init-status.txt"; then
  collect_cloud_init_logs
  cat "$WORK_DIR/cloud-init-status.txt" >&2
  if [ -f "$WORK_DIR/cloud-init-output.log" ]; then
    tail -n 80 "$WORK_DIR/cloud-init-output.log" >&2
  fi
  die "cloud-init did not finish cleanly; refusing to run the acceptance test"
fi

if ! guest_ssh 'set -e; for p in openssh-server curl jq unzip dnsmasq bind9-dnsutils libicu76 libssl3t64 zlib1g libstdc++6 tzdata; do dpkg -s "$p" 2>/dev/null | grep -q "^Status: install ok installed" || { echo "missing package: $p" >&2; exit 1; }; done; test -x /usr/bin/dig; /usr/sbin/dnsmasq --version >/dev/null'; then
  collect_cloud_init_logs
  die "required guest packages are missing; refusing to run the acceptance test"
fi

# The local HTTPS fixture certificate is generated inside the guest. A cloud
# image whose RTC starts at the Unix epoch would reject it as not-yet-valid, so
# align the disposable guest clock with the host before any TLS test.
HOST_EPOCH=$(date +%s)
GUEST_EPOCH=$(guest_ssh 'date +%s' 2>/dev/null || echo 0)
case "$GUEST_EPOCH" in ''|*[!0-9]*) GUEST_EPOCH=0 ;; esac
CLOCK_DELTA=$((GUEST_EPOCH - HOST_EPOCH))
[ "$CLOCK_DELTA" -ge 0 ] || CLOCK_DELTA=$((0 - CLOCK_DELTA))
if [ "$CLOCK_DELTA" -gt 300 ]; then
  log "aligning guest clock (guest=$GUEST_EPOCH host=$HOST_EPOCH)"
  guest_ssh "sudo date -u -s @$HOST_EPOCH" >/dev/null 2>&1 || die "could not set the disposable guest clock"
  GUEST_EPOCH=$(guest_ssh 'date +%s' 2>/dev/null || echo 0)
fi
printf 'host_epoch=%s\nguest_epoch=%s\nclock_delta=%s\n' "$HOST_EPOCH" "$GUEST_EPOCH" "$CLOCK_DELTA" > "$WORK_DIR/clock.txt"

log "copying source and release archives into the guest over SSH"
tar -C "$SRC_DIR" -czf "$WORK_DIR/source.tgz" scripts/install.sh scripts/test-install-systemd.sh testdata/installer-systemd
cp "$CANDIDATE_ZIP" "$WORK_DIR/candidate.zip"
cp "$PREVIOUS_ZIP" "$WORK_DIR/previous.zip"
# shellcheck disable=SC2086
scp $SCP_OPTS -q "$WORK_DIR/source.tgz" "$WORK_DIR/candidate.zip" "$WORK_DIR/previous.zip" test@127.0.0.1:/tmp/
guest_ssh 'sudo mkdir -p /opt/dnsmasq-webui-acceptance && sudo tar -xzf /tmp/source.tgz -C /opt/dnsmasq-webui-acceptance && sudo cp /tmp/candidate.zip /opt/dnsmasq-webui-acceptance/candidate.zip && sudo cp /tmp/previous.zip /opt/dnsmasq-webui-acceptance/previous.zip && sudo chmod 0755 /opt/dnsmasq-webui-acceptance/scripts/test-install-systemd.sh'

case_arg=""
if [ -n "$CASE" ]; then
  case_arg="--case $CASE"
fi

log "running guest acceptance test"
set +e
guest_ssh "sudo env DNSMASQ_WEBUI_TEST_DISPOSABLE_VM=1 /opt/dnsmasq-webui-acceptance/scripts/test-install-systemd.sh --repo-dir /opt/dnsmasq-webui-acceptance --candidate-zip /opt/dnsmasq-webui-acceptance/candidate.zip --previous-zip /opt/dnsmasq-webui-acceptance/previous.zip --evidence-dir /var/tmp/dnsmasq-webui-systemd-evidence $case_arg" > "$WORK_DIR/guest-test.log" 2>&1
GUEST_STATUS=$?
set -e
cat "$WORK_DIR/guest-test.log"

log "collecting guest evidence"
set +e
guest_ssh 'sudo test -d /var/tmp/dnsmasq-webui-systemd-evidence' >/dev/null 2>&1
if [ $? -eq 0 ]; then
  guest_ssh 'sudo tar -C /var/tmp/dnsmasq-webui-systemd-evidence -czf - .' > "$WORK_DIR/evidence.tgz" 2>/dev/null
  if [ -s "$WORK_DIR/evidence.tgz" ]; then
    tar -C "$EVIDENCE_DIR" -xzf "$WORK_DIR/evidence.tgz"
  fi
fi
set -e

copy_early_evidence
printf 'acceleration=%s\nssh_port=%s\nguest_status=%s\n' "$ACCEL_USED" "$SSH_PORT" "$GUEST_STATUS" > "$EVIDENCE_DIR/run-metadata.txt"

log "shutting down guest"
guest_ssh 'sudo poweroff' >/dev/null 2>&1 || true
shutdown_deadline=$(( $(date +%s) + 60 ))
while [ "$(date +%s)" -lt "$shutdown_deadline" ] && kill -0 "$QEMU_PID" 2>/dev/null; do
  sleep 2
done
if kill -0 "$QEMU_PID" 2>/dev/null; then
  kill "$QEMU_PID" 2>/dev/null || true
fi
QEMU_PID=""

if [ "$GUEST_STATUS" -ne 0 ]; then
  log "guest acceptance test failed with status $GUEST_STATUS"
  exit "$GUEST_STATUS"
fi
log "guest acceptance test passed"
