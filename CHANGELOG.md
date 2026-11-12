# Changelog

## 0.0.11 — unreleased

- Harden managed dnsmasq writes with atomic replacement, metadata preservation, snapshots, and rollback.
- Serialize save, startup, restore, reload, and restart operations across request scopes.
- Terminate timed-out or cancelled command process groups and report incomplete cleanup.
- Stop automatic recovery commands after an uncertain apply, preserve its outcome flags, and require operator recovery before further writes; confirm daemon status separately after successful commands.
- Preserve shared draft baselines through refreshes; fix MX defaults, advanced records, loading retry, DHCP provenance, and navigation-loss protection.
- Use in-process server UI clients and local log fan-out rather than public proxy callbacks.
- Preserve unrelated nested logging settings when changing levels or filters, using serialized atomic writes that retain file metadata.
- Keep unfinished editor inputs protected during navigation and make status/loading failures retryable without losing drafts.
- Preserve installer configuration across staged upgrades and add deployment rollback checks.
- Retain bundled defaults for comparison and verify completed application startup before accepting an upgrade of a running service.
- Pin the .NET release toolchain, lock dependencies, remove the unused SignalR client package, and gate release packaging on verification.
- Expand the isolated dnsmasq compatibility and restrictive-umask harness matrix.
- Print the temporary interactive test URL and a cleanup command that removes private container-owned fixture files; report incomplete cleanup.
