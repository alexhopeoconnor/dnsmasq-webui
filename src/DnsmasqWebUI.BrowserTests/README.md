# Browser acceptance tests

This is a standalone Playwright/xUnit project. It is deliberately **not** in
`DnsmasqWebUI.sln`, so ordinary `dotnet test DnsmasqWebUI.sln` neither restores
a browser package nor starts Docker.

Run the complete direct and proxy acceptance workflow with:

```sh
./scripts/run-browser-tests.sh
```

The runner creates a new `/tmp/dnsmasq-webui-smoke.*` mount and uniquely named
Compose project through `smoke-test-harness.sh`, uses an ephemeral loopback app
port, runs the browser suite, records artifacts, and removes only that validated
temporary mount/project/network. Its fixed default is dnsmasq `2.93` under an
application umask of `0077`.

It explicitly refuses `TESTDATA_MOUNT`; the ordinary `testdata-mount` and
ordinary Compose project are never valid browser-test targets. Use `--keep` to
retain the isolated fixture for diagnosis; the runner prints the exact project,
mount, and rendered Compose file needed to inspect or remove it manually.

```sh
./scripts/run-browser-tests.sh --keep --dnsmasq-version 2.93
```

The runner restores the standalone project in locked mode, builds it, installs
Chromium by invoking the generated Playwright assembly through `dotnet exec`, and runs it. Use
`--skip-browser-install` only when Chromium is already installed for Playwright.
It requires Docker, curl, jq, awk, sed, and the pinned .NET SDK.

To use an installed Chrome channel instead of the bundled Chromium, name it
explicitly. The channel has no fallback; if it is unavailable the run fails, and
`browser.json` records both the requested channel and the actual browser version:

```sh
DNSMASQ_WEBUI_BROWSER_CHANNEL=chrome ./scripts/run-browser-tests.sh --skip-browser-install --dnsmasq-version 2.93 --app-umask 0077
```

For a focused development check, set `DNSMASQ_WEBUI_BROWSER_TEST_FILTER` to a
`dotnet test` filter. It is intersected with each route's supported scenarios;
such a run does not establish full browser acceptance.

```sh
DNSMASQ_WEBUI_BROWSER_TEST_FILTER='FullyQualifiedName~Settings_and_both_live_log_panels' \
  ./scripts/run-browser-tests.sh --skip-browser-install
```

## What the runner proves

The suite uses accessible roles, labels, titles, and names wherever the UI
provides them. It runs these targets against the same disposable DNS
fixture:

- Direct loopback application URL at `/`.
- The authenticated Nginx root route runs every non-proxy workflow (settings,
  live logs, downloads, rollback/conflict, and all repair scenarios), excluding
  only the proxy-fault Retry and `/dns` path-base checks.
- Authenticated Nginx proxy at `/dns/`, after recreating only the disposable app
  with `Application__PathBase=/dns`. The proxy strips `/dns` before forwarding,
  while the application emits `/dns` URLs for assets, navigation, downloads, and
  the Blazor circuit. Playwright sends the fixture's HTTP Basic credentials via
  `HttpCredentials`. The runner checks that requests without credentials return HTTP 401.

The workflows cover managed Hosts create/edit/delete with real DNS queries;
managed `host-record` configuration save/restart with real DNS queries; MX
defaults; a cross-page DNS + DHCP + Hosts staged save; stale draft rejection
after a true external file edit and refresh, including the visible conflict before Save
and scoped discard adopting current disk content; a forced apply failure whose
automatic rollback restores the previous live DNS answer; every advanced-record
template through the selector and keyboard; navigation-loss warning; and
proxy path-base assets and navigation.
Refresh checks cover both local editor input and shared staged changes, and prove
that discarding the draft clears the browser's unload warning.

The manual-restore case first makes automatic file recovery fail in the disposable
fixture, repairs that obstacle, and introduces a distinct newer live configuration.
It then fails the manual restore's apply command and verifies recovery of the
immediately preceding file bytes, permissions, ownership, and DNS answers.

Settings/log acceptance changes the runtime log level through the UI and checks
it survives a new document. It observes a new DNS query and a new application
warning in the open log panels, then downloads and checks both log files through
the public URL. The same checks run directly, through authenticated `/`, and
through authenticated `/dns/`.

The runner derives its positive and negative DNS checks from the isolated
Compose project's `dhcp-client-dns-a` container. It also passes scoped external
edit, post-apply, and log collection commands to the test process; none of
those commands can refer to the ordinary mount.

The standard proxy run supplies a bounded, one-shot Retry control. It creates a
marker inside the isolated `/data` mount and briefly faults the proxy's public
status route. The application consumes the marker only when both
`ASPNETCORE_ENVIRONMENT=Testing` and the explicit marker-path setting are
present, then throws before status composition. The marker is atomically
consumed, so Retry exercises a real failure followed by recovery. The direct
run deliberately skips this scenario because it does not need a proxy fault
fixture.

## Optional test settings

The test host is normally configured by `run-browser-tests.sh`. These variables
are useful for a bespoke disposable fixture or for narrowing an investigation:

| Variable | Purpose |
| --- | --- |
| `DNSMASQ_WEBUI_BROWSER_ENABLED` | Must be `true` to run directly; otherwise every scenario is skipped. |
| `DNSMASQ_WEBUI_BROWSER_ISOLATED_TARGET` | Must be `true` to acknowledge a disposable target. |
| `DNSMASQ_WEBUI_BROWSER_URL` | Explicit direct or proxy target URL. |
| `DNSMASQ_WEBUI_BROWSER_HTTP_USERNAME` / `DNSMASQ_WEBUI_BROWSER_HTTP_PASSWORD` | Paired Basic-auth credentials passed to Playwright. |
| `DNSMASQ_WEBUI_BROWSER_STORAGE_STATE` | Optional Playwright storage-state JSON for another authenticated proxy style. |
| `DNSMASQ_WEBUI_BROWSER_EXPECTED_PATH_BASE` | Public prefix such as `/dns`, enabling path-base assertions. |
| `DNSMASQ_WEBUI_BROWSER_DNS_COMMAND` / `DNSMASQ_WEBUI_BROWSER_DNS_ABSENT_COMMAND` | Shell probes with safely quoted `{name}` and `{address}` substitutions. |
| `DNSMASQ_WEBUI_BROWSER_EXTERNAL_EDIT_COMMAND` | Disposable-file edit used by the stale-draft conflict test. |
| `DNSMASQ_WEBUI_BROWSER_APPLY_FAILURE_COMMAND` | Arms one isolated post-write restart failure for rollback coverage. |
| `DNSMASQ_WEBUI_BROWSER_MANUAL_RESTORE_COMMAND` | Controls the disposable manual-restore fixture with quoted `{action}`, `{name}`, and `{address}` substitutions. |
| `DNSMASQ_WEBUI_BROWSER_CONFIG_APPLY_COMMAND` | Independent post-save/restart probe. |
| `DNSMASQ_WEBUI_BROWSER_LOG_COMMAND` | Captures fixture logs beside failure artifacts. |
| `DNSMASQ_WEBUI_BROWSER_FAULT_COMMAND` | Arms a deterministic one-shot server-side failure for Retry coverage. |
| `DNSMASQ_WEBUI_BROWSER_CHANNEL` | Optional Playwright Chromium channel such as `chrome`. An unavailable explicit channel fails the run; there is no fallback. |
| `DNSMASQ_WEBUI_BROWSER_HOLD_APPLY_COMMAND` | Isolated helper command with an `{action}` placeholder; holds the disposable restart helper for deterministic busy-save evidence. |
| `DNSMASQ_WEBUI_BROWSER_LEASE_POLL_COMMAND` | Isolated helper command with `{action}`, `{name}`, and `{address}`; appends/removes one owned lease row for observable polling evidence. |
| `DNSMASQ_WEBUI_BROWSER_TIMEOUT_SECONDS` | Browser/control-command timeout, default `30`. |

When explicitly enabled, an unavailable browser or target is a failure—not a
quiet skip—so a broken CI fixture cannot look green.

## Failure artifacts

The runner writes its smoke/proxy logs, TRX files, Compose status, and managed
file metadata beneath `artifacts/browser/`. Every browser scenario records its
actual browser version and requested channel in `browser.json`; a failed
scenario also adds a Playwright trace, screenshot, HTML, console output, URL,
JSON metadata, and the scoped harness log command output. The CI browser job
uploads this entire directory even when the test fails.

The repair regressions additionally require a real keyboard for the DHCP lease
and MAC fields on desktop and narrow layouts, stable row/input DOM identity
across a rendered lease poll and duplicate deletion, read-only external DHCP
rows, structured `host-record` family validation and dual-stack A/AAAA save,
reopen and removal, DNS record replacement confirmations, and a mounted editor
while category chips filter tables. Save-dialog coverage includes Tab/Shift+Tab
containment, Escape/focus restoration, narrow footer/scroll reachability,
repeated open/close, delayed module import during navigation, and a real busy
save that cannot be dismissed until the held restart helper is released.
Associated labels are required for the DHCP option/TFTP controls (`Preset`,
`tftp-root`, `Append dhcp-boot`, `Append pxe-service`,
`Append dhcp-option-pxe`).

The isolated lease fixture appends one uniquely named lease to the configured
`/data` lease file and removes only that row in a finally block; it never
replaces client leases or relies on a browser `/api/leases` request. The
hold-apply fixture replaces only the disposable container's restart helper,
validates Compose/project/mount ownership, and restores the original helper
after releasing any observed wrapper. Neither helper touches the host service
or the repository restart script.
