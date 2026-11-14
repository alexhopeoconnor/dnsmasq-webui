# Changelog

## 0.0.11 — unreleased

- Preserve DHCP editor identity and unfinished MAC/lease input through typing, lease polling and row removal; associate DHCP controls with their labels.
- Validate structured host-record IPv4/IPv6 fields before staging, while retaining valid raw multi-owner syntax.
- Preserve unfinished DNS record editors when filtering categories and confirm editor replacement before discarding local input.
- Use a native Save dialog with contained keyboard focus, guarded Escape dismissal and focus restoration.
- Add installed-Google-Chrome acceptance for browser editor and keyboard regressions, recording the actual browser used.
- Harden managed dnsmasq writes with atomic replacement, metadata preservation, snapshots, and rollback.
- Serialize save, startup, restore, reload, and restart operations across request scopes.
- Terminate timed-out or cancelled command process groups and report incomplete cleanup.
- Stop automatic recovery commands after an uncertain apply, preserve its outcome flags, and require operator recovery before further writes; confirm daemon status separately after successful commands.
- Preserve validation timeout, cancellation and cleanup results through save, restore and startup; block further DNS operations after uncertain validator termination while still attempting file rollback.
- Preserve shared draft baselines through refreshes; fix MX defaults, advanced records, loading retry, DHCP provenance, and navigation-loss protection.
- Show managed Hosts conflicts immediately after refresh and offer a scoped discard/reload that preserves unrelated staged changes.
- Preserve every whitespace-separated Hosts alias when parsing and writing records, so alias-only external edits participate in conflict detection.
- Use in-process server UI clients and local log fan-out rather than public proxy callbacks.
- Stop log-panel initialization and queued updates after disposal so navigating away during asynchronous setup cannot break the browser circuit.
- Preserve unrelated nested logging settings when changing levels or filters, using serialized atomic writes that retain file metadata.
- Keep unfinished editor inputs protected during navigation and make status/loading failures retryable without losing drafts.
- Preserve installer configuration across staged upgrades and add deployment rollback checks.
- Retain bundled defaults for comparison and verify completed application startup before accepting an upgrade of a running service.
- Add an opt-in disposable VM fixture for genuine-binary installation, real systemd startup receipts, service-state preservation and rollback.
- Pin the .NET release toolchain, lock dependencies, remove the unused SignalR client package, and gate release packaging on verification.
- Normalize generated release payload permissions so restrictive build umasks do not prevent custom service accounts from loading the native runtime; verify package startup as an unprivileged user.
- Record command exit status and source provenance for acceptance runs; add a nonpublishing manual exercise of the shared release prerequisites.
- Expand the isolated dnsmasq compatibility and restrictive-umask harness matrix.
- Print the temporary interactive test URL and a cleanup command that removes private container-owned fixture files; report incomplete cleanup.
- Discover temporary harness resources independently of the mount directory, verify ownership before cleanup, and preserve unrelated projects and image tags.
