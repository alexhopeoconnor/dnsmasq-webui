# Genuine-systemd installer acceptance fixture

This directory supports the opt-in `scripts/test-install-systemd.sh` test. It
runs the real installer against a real systemd PID 1, a real `Type=exec`
service and a disposable dnsmasq instance. It is intentionally **not** part of
`scripts/test-shell.sh` and must never run on a workstation or in the ordinary
Docker harness.

## Safety model

- The guest test refuses to run unless all of these are true: root, PID 1 is
  `systemd`, `DNSMASQ_WEBUI_TEST_DISPOSABLE_VM=1`, and
  `/var/lib/dnsmasq-webui-disposable-vm` exists.
- The VM runner uses one disposable Debian 13 cloud image with a qcow2 overlay.
  It exposes only a loopback SSH forward (`127.0.0.1:<ephemeral> -> 22`). It
  does not create a bridge, host DNS/DHCP listener, host service or Docker
  socket mount.
- The repository is mounted read-only in the tooling container. The guest
  receives a tar of `scripts/install.sh`, `scripts/test-install-systemd.sh`
  and this fixture directory over SSH, plus the two release archives.
- QEMU/KVM runs only inside the disposable tooling container. No QEMU, libvirt
  or cloud-image package is installed on the host.
- Evidence is written under
  `artifacts/reliability/final-completion/systemd-vm-*/`. The runner can chown
  only that mounted evidence tree to the invoking uid/gid.

## Inputs

- `--candidate-zip PATH`: genuine candidate `dnsmasq-webui-linux-x64.zip`
  (must contain `installer-preflight` and a side-effect-free `--version`).
- `--previous-zip PATH`: genuine public v0.0.10
  `dnsmasq-webui-linux-x64.zip`. v0.0.10 has no safe `--version` path; the test
  installs and exercises it only as a real service.
- `--repo-dir DIR`: checkout containing `scripts/install.sh`.
- `--evidence-dir DIR`: evidence output (guest path).
- `--case NAME` (repeatable): subset of cases; default all.
- `--keep`: retain the guest work directory.

## Cases

| Case | What it proves |
|------|----------------|
| `active-enabled` | Candidate startup receipt is accepted with real systemd MainPID; active+enabled state, unit, settings, env and external overrides are preserved; real DNS answer after the app-created managed overlay. |
| `inactive-enabled` | Installer leaves a previously stopped but enabled service stopped; manual start proves the installed candidate works. |
| `inactive-disabled` | Installer leaves a previously stopped and disabled service stopped/disabled; manual start does not enable it. |
| `custom-account` | The installer chowns the one-time probe to the unit's `User=`/`Group=`; the app writes the receipt and restarts dnsmasq through a test-only sudo helper. |
| `rollback-exit` | Candidate exits before receipt (missing main config); old binary, env/settings bytes, active+enabled state and healthy old service are restored. |
| `rollback-missing-receipt` | Candidate is active but cannot write the receipt (`ProtectSystem=strict`); installer times out instead of treating `is-active` as success, then rolls back. |
| `rollback-stale-receipt` | An `ExecStartPre` writes a stale token/PID receipt and makes the probe directory unwritable; installer rejects it and rolls back. |
| `rollback-timeout` | Candidate is active but a slow `RestartCommand` prevents hosted startup completion before the configured timeout; installer rolls back. |

The candidate must create the managed config/hosts files and invoke
`RestartCommand` during each upgrade. The fixture removes the seeded managed
config before the installer runs; the old daemon keeps its already-loaded
records for the pre-upgrade DNS probe.

For the two successful cases, a fixture-only `ExecStartPost` observer records
the genuine one-time token, the genuine application `ready` receipt and
systemd's `MainPID` at start/ready into
`/var/lib/dnsmasq-webui-receipt-observation`. It is read-only with respect to
the probe and never creates or changes `ready`; the acceptance assertion checks
that the token in `ready` matches the observed token and that its PID matches
the real `systemctl show -p MainPID` value.

## Release transport

The real `install.sh` runs unchanged. The guest maps `api.github.com` and
`fixture.invalid` to `127.0.0.1`, trusts a test CA and runs a local HTTPS static
server (`release-fixture.py`). The server returns the same GitHub release JSON
shape and serves the supplied archives. No curl wrapper, installer patch or
fake app receipt is used.

## Tooling image and VM runner

Build the disposable tooling image (one time; coordinator-owned):

```sh
docker build -t dnsmasq-completion-systemd-vm-tools:local \
  testdata/installer-systemd/vm
```

Run from the repository root. This is the only Docker launch; it is not
privileged and mounts no host service socket:

```sh
mkdir -p /tmp/opencode/dnsmasq-webui-vm/run-work \
  artifacts/reliability/final-completion/systemd-vm
docker run --rm --name dnsmasq-completion-systemd-vm \
  --device /dev/kvm \
  -v /tmp/opencode/dnsmasq-webui-vm/cache:/cache:ro \
  -v "$PWD:/src:ro" \
  -v "$PWD/path/to/candidate.zip:/inputs/candidate.zip:ro" \
  -v "$PWD/path/to/v0.0.10-linux-x64.zip:/inputs/previous.zip:ro" \
  -v "$PWD/testdata/installer-systemd/vm:/runner:ro" \
  -v /tmp/opencode/dnsmasq-webui-vm/run-work:/work \
  -v "$PWD/artifacts/reliability/final-completion/systemd-vm:/evidence" \
  -e ACCEL=auto -e BOOT_TIMEOUT=2400 \
  -e EVIDENCE_UID="$(id -u)" -e EVIDENCE_GID="$(id -g)" \
  dnsmasq-completion-systemd-vm-tools:local
```

Omit `--device /dev/kvm` and set `ACCEL=tcg` for software emulation. Set
`CASE=active-enabled` (or another case) for a focused run. The runner verifies
the Debian `SHA512SUMS.trixie`, creates the overlay and NoCloud seed, waits for
cloud-init, copies inputs over SSH, runs the guest test and copies evidence
back.

Cache inputs (download once, read-only):

- Base image:
  `https://cloud.debian.org/images/cloud/trixie/latest/debian-13-genericcloud-amd64.qcow2`
  plus `SHA512SUMS`.
- Previous release:
  `https://github.com/alexhopeoconnor/dnsmasq-webui/releases/download/v0.0.10/dnsmasq-webui-linux-x64.zip`
  (sha256 `9f7b1ababdb65433c1a0e96f2a4d0d51682eb2c757d50dc54f948a69f878b67a`).

Debian 13 is required because its `dnsmasq` is 2.91 (the application minimum).
The guest also installs `libicu76`, `libssl3t64`, `zlib1g`, `libstdc++6`,
`tzdata` and `bind9-dnsutils`; invariant globalization is not used.

## Evidence

The guest writes `environment.txt`, `SUMMARY.txt` and per-case:
`assertions.txt`, `installer.log`, `state.before.txt`, `state.after.txt`,
`state.after-install.txt` where applicable, `dns.before.txt`, `dns.after.txt`,
`http.before.txt`, `http.after.txt`, `journal-app.txt` and
`journal-dnsmasq.txt`. The runner adds `guest-test.log`, `console.log`,
`cloud-init-status.txt` and `run-metadata.txt`.

## Known limits

- The local release transport is a fixture; the app binaries and service
  management are genuine.
- KVM or TCG inside the disposable container is required; a host package
  install is not part of this fixture.
- The test is destructive by design and must only run in the disposable VM.
