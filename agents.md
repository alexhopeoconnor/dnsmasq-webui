# Agent instructions: dnsmasq-webui

## Test harness (Docker)

The test harness runs the app and dnsmasq in Docker with DHCP clients so you can test the UI and effective config against real dnsmasq.

**Script:** `scripts/prepare-test-mount.sh`  
**Compose file:** `docker-compose.test.yml`

### Start the harness

From the repo root:

```bash
./scripts/prepare-test-mount.sh
```

This will:

1. Run `docker compose down`, then sync `testdata/` → `testdata-mount/` (preserving mount contents unless you pass `--clear`). Sync skips `leases` and `zz-dnsmasq-webui.conf` / `zz-dnsmasq-webui.hosts` so rebuilds keep DHCP leases and UI-written managed files.
2. Optionally remove managed `*dnsmasq-webui*.conf` / `*dnsmasq-webui*.hosts` in the mount **only** if you pass `--reset-managed`.
3. Resolve the requested dnsmasq version (`latest` by default) to a concrete value when building images.
4. Run `docker compose -f docker-compose.test.yml up -d` (add `--build` / `--no-cache-build` when you need a rebuild).

- **Quick restart (no image rebuild):** `./scripts/prepare-test-mount.sh --no-build`
- **Force a fresh image build:** `./scripts/prepare-test-mount.sh --no-cache-build`
- **Pin dnsmasq version:** `./scripts/prepare-test-mount.sh --dnsmasq-version 2.91 --build`
- **Use distro package:** `./scripts/prepare-test-mount.sh --dnsmasq-version distro --build`
- **Prepare mount only (no start):** `./scripts/prepare-test-mount.sh --prepare-only`  
  This performs no Docker or network calls. Then start manually with the requested version printed by the script: `TESTDATA_MOUNT=./testdata-mount DNSMASQ_VERSION=<requested-version> docker compose -f docker-compose.test.yml up -d [--build]`
- **Preserve mount (e.g. keep leases and managed config):** default; also use `./scripts/prepare-test-mount.sh --no-build` for a quick up without rebuilding images.
- **Drop managed conf/hosts only (keep leases):** `./scripts/prepare-test-mount.sh --reset-managed` (often combined with `--build`).

App is at **http://localhost:8080**. Main config path in the container is `/data/dnsmasq-test.conf`; managed file is `zz-dnsmasq-webui.conf` in the same directory. The app service has a healthcheck (`GET /healthz/ready`); DHCP client services use `depends_on: app: condition: service_healthy` so they start only after the app (and dnsmasq) is ready.

### Isolated end-to-end smoke test

```bash
./scripts/smoke-test-harness.sh --dnsmasq-version 2.91
./scripts/smoke-test-harness.sh --dnsmasq-version 2.93 --dnsmasq-features dnssec-nftset
./scripts/smoke-test-harness.sh --app-umask 0077 --fresh-managed-hosts
```

This uses a separate Compose project and a fresh temporary mount, so it does not stop or alter the normal harness. It seeds a managed config and hosts overlay before dnsmasq starts, then proves the app's startup apply command made both records resolvable. It also verifies the API's config include order and authoritative Hosts source inventory. Use `--keep` to retain the project and mount for debugging.

`--app-umask 0077` applies the restrictive umask to the container application process, not merely to the invoking shell. Pair it with `--fresh-managed-hosts` to prove startup creates a daemon-readable `0644` managed Hosts file. The harness accepts mounts only inside this checkout, `/tmp`, or `/var/tmp`; it never operates on the ordinary mount from an isolated test.

For temporary interactive testing, run `./scripts/smoke-test-harness.sh --dnsmasq-version 2.93 --keep`. It prints the UI's loopback URL and an exact `scripts/cleanup-test-harness.sh MOUNT PROJECT` command. Use that command to remove its containers, external bridge, image tag and private temporary files; shared image layers/build cache remain. Do not run the ordinary harness's `--tidy` to clean up an isolated project.

Keep the printed project and mount identities. Cleanup must still discover and remove owned Docker resources if the mount or generated Compose file has disappeared. Ambiguous ownership, foreign network endpoints, and Docker errors are failures, not evidence that a resource is absent. Preserve any wanted test edits before replacing a retained fixture; `/tmp` contents are disposable.

### Browser acceptance

```bash
./scripts/run-browser-tests.sh --dnsmasq-version 2.93
```

The standalone Playwright project is intentionally outside the normal solution test run. The runner owns a unique `/tmp/dnsmasq-webui-smoke.*` mount and Compose project, rejects `TESTDATA_MOUNT`, tests direct and authenticated `/dns/` proxy paths, and preserves diagnostics in `artifacts/browser/`.

Acceptance evidence must identify the actual source commit/tree and before/after cleanliness. A focused filter is development evidence, not a full acceptance run. Preserve earlier reports and their limitations when superseding them; a later reconstruction cannot prove the original environment or change the chronology of retrospective regressions.

For installed Google Chrome, set `DNSMASQ_WEBUI_BROWSER_CHANNEL=chrome` and pass
`--skip-browser-install`. Record the actual browser version; an explicitly requested
channel must fail if unavailable, without silently falling back to Chromium.
Use real keyboard events for typing, caret and focus regressions: filling an input
in one operation cannot establish that successive keystrokes retain focus.

Keep DHCP render identity independent of editable values and projection occurrence
IDs. Page-owned input buffers must survive lease polling and known row mutations.
Preserve source provenance and recheck current editability; value-based projection
matching must never promote an external duplicate into an editable managed row.
DNS category filtering must preserve mounted editors. Confirm actual replacement
of dirty editor input, and validate structured address fields without narrowing the
valid raw dnsmasq syntax. Modal focus/lifecycle changes must retain the save flow's
current busy-state dismissal policy and recovery behavior.

### Stop the harness

```bash
./scripts/prepare-test-mount.sh --stop
```

Runs `docker compose -f docker-compose.test.yml down` (stops and removes containers/networks). Does not change the mount directory.

### Clean (stop + clear mount)

```bash
./scripts/prepare-test-mount.sh --tidy
```

Stops the harness and deletes the contents of `testdata-mount/` so the next run starts from a clean sync of `testdata/`. Permission failures are reported; do not treat an incomplete cleanup as a clean mount.

### Custom paths

- `--source DIR` — Source to sync from (default: `testdata`)
- `--mount DIR` — Mount directory (default: `testdata-mount`). The script exports `TESTDATA_MOUNT=./DIR` when you use `--mount`, so compose uses it. For clear/tidy safety it must be inside this checkout, `/tmp`, or `/var/tmp`.
- `--dnsmasq-version V` — Dnsmasq version for the harness image: `latest` (default), `distro`, or an exact upstream version like `2.91`.
- `--reset-managed` — After sync, delete `*dnsmasq-webui*.conf` and `*dnsmasq-webui*.hosts` under the mount so the app recreates them.
- `--no-cache-build` — Force a fresh image build with `docker compose build --pull --no-cache` before start.

Example: sync from a custom dir and start:

```bash
./scripts/prepare-test-mount.sh --source myfixtures --mount mymount
```

### Help

```bash
./scripts/prepare-test-mount.sh -h
```

## Unit tests

From the repo root:

```bash
dotnet test
```

Build only: `dotnet build`. Verify checked-in dependency locks with `dotnet restore --locked-mode`.

Delivery regressions: `./scripts/test-shell.sh` (temporary files and mocked service commands only).

Real Docker cleanup acceptance is opt-in: `./scripts/test-cleanup-test-harness-docker.sh`.
Real systemd acceptance uses the disposable VM documented in
[`testdata/installer-systemd/README.md`](testdata/installer-systemd/README.md).
Never run `scripts/test-install-systemd.sh` on the workstation; its systemd/DNS
operations belong only to that marked guest. Keep genuine-binary/systemd evidence
distinct from mocked service-command tests, and record any unavailable checks explicitly.

Validation-process uncertainty is part of the transaction contract. Unconfirmed cleanup or an exception without a trustworthy completion result must block the singleton coordinator, still attempt all file restoration with a fresh bounded token, and suppress recovery apply commands. Confirmed validator cleanup permits subsequent corrected work even after timeout or cancellation. Preserve the stricter existing apply-command policy. UI recovery messages must distinguish restored files from unresolved process state.

The Hosts conflict notice and save-time conflict check share the same pure document comparison. Refresh must retain the first draft baseline. Scoped Hosts discard first obtains a successful replacement read, then clears only Hosts work while retaining other staged changes.

CI includes pinned 2.91/2.93, explicit DNSSEC/nftset capabilities, and distro minimum-version enforcement. A manual workflow run additionally resolves latest upstream. Branch, PR and release workflows share package checks for all four release RIDs, including pinned framework versions and the side-effect-free `--version` command on matching native Docker hosts. Release publication waits for those checks.

`scripts/record-verification-context.sh --artifacts DIR --check NAME -- COMMAND ...`
records source and command provenance while preserving the command's exit status. The
browser runner already wraps individual test runs; do not wrap it again. The manual
release-readiness workflow has no publication job and can deliberately fail the shared
validation prerequisite to demonstrate a skipped gate. Adding or locally checking this
workflow does not establish that it has run remotely; keep GitHub write authorization
and release publication separate from local acceptance.

## Test data

- **testdata/** — Source for the harness mount. Synced to `testdata-mount/` by `prepare-test-mount.sh`. Unit tests read from the copy in the test output dir. See **testdata/README** for the full layout.
- **testdata/dnsmasq-test.conf** — Harness main config (`/data/dnsmasq-test.conf`). Richer config: multiple `server=`, `addn-hosts=`, `address=`, `listen-address=`, `conf-dir=/data/dnsmasq.d`.
- **testdata/dnsmasq.d/** — Included configs (01-other.conf, 02-servers.conf, 03-more.conf, dhcp.conf). App creates `zz-dnsmasq-webui.conf` here when running.
- **testdata/hosts**, **testdata/hosts.extra** — Addn-hosts files so effective config has multiple addn-hosts; UI can show source per path.

## When adding new effective-config options

When adding a new dnsmasq option to the Effective Config UI (new key in `DnsmasqConfKeys`, section, kind map, parser/write behavior, tooltip, etc.):

1. **Option help:** Add the option key (lowercase, e.g. `no-round-robin`) to the `OPTION_KEYS` list in `scripts/extract-option-help.sh` (keep in sync with `EffectiveConfigSections`). Then run `./scripts/extract-option-help.sh` so `wwwroot/option-help/<key>.html` is generated if the option exists in the dnsmasq man page.
2. **Testdata (optional):** To show the option in the UI when using the harness or testdata, add a line to e.g. `testdata/dnsmasq.d/03-more.conf` and update `testdata/README` if needed.
