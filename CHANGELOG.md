# Changelog

## 0.0.11 — unreleased

- Harden managed dnsmasq writes with atomic replacement, metadata preservation, snapshots, and rollback.
- Serialize save, startup, restore, reload, and restart operations across request scopes.
- Terminate timed-out or cancelled command process groups and report incomplete cleanup.
- Preserve shared draft baselines through refreshes; fix MX defaults, advanced records, loading retry, DHCP provenance, and navigation-loss protection.
- Use in-process server UI clients and local log fan-out rather than public proxy callbacks.
- Preserve installer configuration across staged upgrades and add deployment rollback checks.
- Pin the .NET release toolchain, lock dependencies, remove the unused SignalR client package, and gate release packaging on verification.
- Expand the isolated dnsmasq compatibility and restrictive-umask harness matrix.
