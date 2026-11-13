# dnsmasq-webui

<div align="center">
  <img src="src/DnsmasqWebUI/wwwroot/logo.webp" alt="dnsmasq-webui logo" width="200">
</div>

A self-hosted web UI for managing [dnsmasq](https://thekelleys.org.uk/dnsmasq/doc.html) configuration and hosts. It runs alongside your existing dnsmasq setup, shows its effective configuration with provenance, and maintains one managed overlay; it does not replace dnsmasq or edit arbitrary external config files.

---

## Purpose and features

**Purpose:** Point the UI at your dnsmasq config (and optionally hosts). Use the browser to inspect effective configuration, manage safe overlay settings, managed hosts, and (if you use DHCP) reservations. Apply changes with a configurable restart command.

**Features:**

- View effective **dnsmasq config** (main config + includes), with per-option source and clear managed/readonly state.
- Edit supported settings through one **managed config overlay**, leaving main config and other included files as external, read-only inputs.
- **Managed hosts file** (addn-hosts) editable in the UI; app writes a single managed hosts file and includes it via the managed config.
- **DHCP host entries** (reservations) if you use DHCP; edit in the UI, written into the managed config.
- **Restart dnsmasq** after config changes (configurable command, e.g. `systemctl restart dnsmasq`), so `.conf` includes are re-read.
- Optional **status** and **recent logs** commands (e.g. systemctl/journalctl or custom scripts) shown on the Dnsmasq page.
- **Minimum dnsmasq version** check (configurable; e.g. 2.91). The UI can refuse to start or block config save if the detected version is too old. Version is shown on the Dnsmasq page with a link to release notes.
- **Readiness endpoint** `GET /healthz/ready` for orchestration (Kubernetes, Docker, load balancers). Returns healthy when dnsmasq version meets the minimum and, if configured, dnsmasq is running. The Docker image includes a HEALTHCHECK that uses this endpoint.
- **Self-contained Linux binaries** per OS/arch (RID); no .NET install required. Can run in Docker or directly on the host.

<!-- SUGGESTED SCREENSHOT: MAIN CONFIG OR CONFIG EDITOR PAGE IN THE BROWSER -->

---

## Operating model for local DNS

dnsmasq-webui is designed as a **managed overlay**, not as a general-purpose editor for every file on the host:

- The app writes one managed dnsmasq config file and one managed hosts file.
- Your main config and other included sources remain visible with provenance but are treated as external inputs.
- Safe last-wins settings can be overridden through the managed file; values that cannot be safely removed or negated remain protected.
- Every save creates backups, validates dnsmasq, applies managed `.conf` changes with a full restart (or Hosts-only changes with a lightweight reload), and restores the previous managed files automatically if validation or apply fails.
- Apply success is checked against the configured daemon status command. If an apply times out, is cancelled, or cannot confirm process cleanup, the app restores files without retrying the uncertain command. It reports **Manual recovery required** and blocks further mutations until an operator checks the command and daemon state and restarts the UI. This prevents an automatic recovery attempt from overlapping work still running in dnsmasq or a service manager.
- Validation also preserves process completion information. If the validator's cleanup cannot be confirmed, or execution throws without a trustworthy completion result, the current operation still attempts file restoration but blocks later DNS mutations. Startup restores its snapshots and fails without issuing a recovery restart. Check the reported process and daemon state before restarting the UI; restored files alone do not establish that a process has stopped. An ordinary validation error, timeout, or cancellation with confirmed cleanup allows corrected subsequent work.
- Managed writes replace only regular, singly linked files. Existing owner, group, mode, ACLs and supported security labels are retained; new managed Hosts files are explicitly `0644` even under a restrictive umask. Symlinks, nonregular files, multiply linked files, and unsupported integrity/capability labels fail before replacement.
- The Hosts page shows managed, system, `addn-hosts`, and `hostsdir` sources separately. Refresh before editing if an external tool also writes these files.
- Refresh preserves a draft's original baseline. If the source changes externally, save refuses the stale draft until you explicitly discard/reload it; refresh never silently rebases an edit.
- After a successful Hosts refresh, an external managed-file change is shown immediately. **Discard Hosts draft and reload** adopts a successfully read disk snapshot and discards only Hosts work; staged DNS and DHCP changes remain. A failed reload retains the Hosts draft and offers Retry.
- Shared staged changes survive internal navigation. Page-local unfinished input is separately tracked and prompts before navigation or refresh would discard it.
- The legacy raw managed-config API (`/api/config/managed`) is retired and returns HTTP 410. It is not a supported automation boundary; use the Effective Config and Hosts workflows so changes receive the same validation, conflict checks, backup, reload, and rollback protections.

Host installs and generated systemd services bind to loopback (`127.0.0.1:8080`) by default. For an internal deployment, put Traefik (or another reverse proxy) in front of that loopback address. Authentication is intentionally delegated to that boundary, for example Authentik through Traefik. Do not expose the app's management port directly unless you have separately established an appropriate network and authentication boundary. An explicit `ASPNETCORE_URLS` setting always overrides the local default.

### Reverse proxy and a path prefix

The server-rendered UI uses in-process application services, so saves, status, logs and downloads do not make a second callback through the public proxy or depend on browser cookies. To publish it below a prefix such as `https://dns.example/dns/`, set `Application__PathBase=/dns`. Both proxies that preserve `/dns` upstream and proxies that strip it are supported; generated assets, downloads and the Blazor connection remain below `/dns/`.

If `ForwardedHeaders__Enabled=true`, explicitly list the proxy with indexed environment keys (for example `ForwardedHeaders__KnownNetworks__0=10.0.0.0/24`, or a JSON array in configuration). Configured entries and loopback proxies may supply forwarded scheme/client headers; the application does not trust arbitrary forwarded headers or `X-Forwarded-Prefix`.

The Hosts source inventory reports what the application read and what the parsed configuration references. It is not evidence that dnsmasq itself opened every source or that a live DNS lookup resolved from it; use the isolated DNS acceptance checks for that distinction.

```bash
ASPNETCORE_URLS=http://127.0.0.1:8080
```

---

## Quick start and install

**Prerequisites:** Linux. dnsmasq (or a dnsmasq container) should already be set up. For the install script: `curl`, `jq`, Info-ZIP `unzip`, and standard Linux utilities including `timeout` and `stat`. (WSL may work but is untested.)

### Install from release

The recommended way to get a prebuilt binary is the **install script**. It picks the right build for your OS/arch, installs to a user or system directory, and can create a `dnsmasq-webui` symlink so you can run it from the terminal.

**Quick start:**

```bash
curl -sSL https://raw.githubusercontent.com/alexhopeoconnor/dnsmasq-webui/master/scripts/install.sh | sh
```

**From a git clone:**

```bash
./scripts/install.sh
```

By default the script installs to **`~/.local/share/dnsmasq-webui`** and creates a symlink at `~/.local/bin/dnsmasq-webui` if that directory exists and is writable (so you can run `dnsmasq-webui` if `~/.local/bin` is in your PATH). Then configure (see [Configuration](#configuration)) and run:

```bash
dnsmasq-webui
# or
~/.local/share/dnsmasq-webui/dnsmasq-webui
```

**System-wide install (requires sudo):**

```bash
sudo ./scripts/install.sh --system
```

Installs to `/opt/dnsmasq-webui` and symlinks `/usr/local/bin/dnsmasq-webui`. Run with `dnsmasq-webui` from any terminal.

**Install as a systemd service (start on boot or at login):**

On systemd-based systems you can install a unit so the app runs as a service. Use `--service` alone for a **user** service (no sudo; starts when you log in), or with `--system` for a **system** service (requires sudo; starts at boot).

```bash
./scripts/install.sh --service                    # User service (no sudo)
sudo ./scripts/install.sh --system --service     # System service (starts at boot)
```

After install: configure the app (see [Configuration](#configuration)), then start the service: `systemctl --user start dnsmasq-webui` or `sudo systemctl start dnsmasq-webui`. User services run only when you’re logged in unless you enable linger: `loginctl enable-linger`. Updates preserve an existing unit and its enabled/running state. Switching between a user and system service is explicit: stop and remove the previous installation’s unit first. New units are enabled but left stopped until configured.

**Configure at install:** You can pass config when installing so the app and service are configured in one step. Use **`--set KEY=VALUE`** (e.g. `--set Application__ApplicationTitle=Tree DNS` or `--set ASPNETCORE_URLS=http://127.0.0.1:8080`) or **env vars** with prefix **`DNSMASQ_WEBUI_`** (e.g. `DNSMASQ_WEBUI_Application__ApplicationTitle=Tree DNS`). With `sudo`, env vars are not passed to the script by default—use `--set` or `sudo -E`. The script writes an env file used by the service (system: `/etc/default/dnsmasq-webui`; user: `install-dir/dnsmasq-webui.env`) and sets new host services to listen on **`127.0.0.1:8080`** by default. Use `ASPNETCORE_URLS=http://0.0.0.0:8080` only when a separate, trusted network and authentication boundary protects the port.

```bash
sudo ./scripts/install.sh --system --service --set Application__ApplicationTitle=Tree\ DNS --set Dnsmasq__MainConfigPath=/etc/dnsmasq.conf --set Dnsmasq__RestartCommand="systemctl restart dnsmasq"
```

**Update to latest release:**

```bash
./scripts/install.sh --update
```

Reinstalls the latest release into the default user directory (~/.local/share/dnsmasq-webui). Existing env files (`/etc/default/dnsmasq-webui` or `install-dir/dnsmasq-webui.env`) are **not overwritten** on update unless you pass `--set` or `DNSMASQ_WEBUI_*` again.

**Uninstall:**

```bash
./scripts/install.sh --uninstall               # Remove services and symlinks only (keeps install dir)
./scripts/install.sh --uninstall --purge         # Also remove default install dir (~/.local/share/dnsmasq-webui)
sudo ./scripts/install.sh --uninstall --purge --system   # Also remove /opt/dnsmasq-webui
./scripts/install.sh --uninstall --purge --dir /path/to/dir   # Purge a specific install dir
```

**Custom directory or specific version:**

```bash
./scripts/install.sh --dir /opt/dnsmasq-webui
./scripts/install.sh --version v1.0.0
```

**If the binary fails to run** (e.g. `TypeLoadException` or glibc errors): use the install script with `--build-from-source` so the app is built for your machine. This requires the .NET SDK and a **git clone** (it does not work when installing via `curl ... | sh`). Clone the repo, then run `./scripts/install.sh --build-from-source`. The script checks that .NET is installed and selects a portable Linux RID, including on Ubuntu. It checks the candidate runtime before replacing an existing installation.

**Configuration:** Set at least `Dnsmasq__MainConfigPath` to your main dnsmasq config. See [Configuration](#configuration) for all options.

<!-- SUGGESTED SCREENSHOT: TERMINAL SHOWING INSTALL.SH OUTPUT AND "Run: dnsmasq-webui" -->

### Switching to a different release

Re-run the install script with the same `--dir` (or default) and the desired `--version`. It downloads/builds into a sibling staging directory, runs the candidate’s side-effect-free `--version` check, preserves existing `appsettings*.json` and environment settings, then replaces the application directory. New release settings remain available separately in `bundled-defaults/` for comparison. Old binaries and static assets are replaced completely; a previous installation is retained at the printed backup path. Previously stopped services remain stopped.

For a previously running service, the installer waits for the application to finish hosted startup and acknowledge a one-time token with the service's current process ID. A failed activation, startup failure, or missing acknowledgement restores the previous installation and restarts its UI service. The default startup deadline is 30 seconds; use `DNSMASQ_INSTALL_STARTUP_TIMEOUT_SECONDS` for a slower machine. The temporary private `.dnsmasq-webui-startup/` directory is removed after verification or recovery. This verifies application startup; live DNS answers remain a separate acceptance check.

`--set` changes only the keys supplied; other environment settings remain intact. New settings take precedence over existing values. Existing systemd environment files are preserved as data, including quoting and multiline records; **do not source them as shell scripts**. For manual runs, configure `appsettings.json` or pass explicit environment variables.

The current installer requires releases **v0.0.11 or later**, which declare a safe runtime probe. To install an older release, use the installer from that release’s source tag. To select the latest release, use `--update` or omit `--version`. The installation lock prevents concurrent upgrades; after an interrupted installer, remove a reported stale lock only after confirming no installer is running.

---

## Running with dnsmasq in Docker

If you run dnsmasq in a container and want the UI in the **same** container, you have two main options.

### Option A: Use this repo’s image (app + dnsmasq in one image)

Build the image from this repo’s **Dockerfile**. It builds the app and installs dnsmasq in one image. The **entrypoint** (`scripts/entrypoint.sh`) starts dnsmasq when `DNSMASQ_CONF` is set, then runs the app.

**Build and run:**

```bash
docker build -t dnsmasq-webui .
docker run -d -p 127.0.0.1:8080:8080 \
  -e DNSMASQ_CONF=/data/dnsmasq.conf \
  -e Dnsmasq__MainConfigPath=/data/dnsmasq.conf \
  -e Dnsmasq__RestartCommand="/app/restart-dnsmasq.sh" \
  -v /path/on/host:/data \
  --cap-add=NET_ADMIN \
  dnsmasq-webui
```

Mount your dnsmasq config directory as `/data` (or adjust paths and env vars). The app and dnsmasq both use files under `/data`. The image listens on all **container** interfaces so Docker networking works, while the example publishes it only on the host loopback address. To publish the port to the LAN, use an explicit `-p 8080:8080` mapping only behind an appropriate authentication and network boundary.

### Option B: Build your own image (self-contained binary from a release)

The self-contained publish **works in a container** (it’s a Linux binary). You can add it to your own dnsmasq image by copying a release zip and unzipping into the image (no need to run the install script inside the container).

**Example Dockerfile** (extend a Debian-based dnsmasq image with the [.NET native runtime dependencies](https://learn.microsoft.com/dotnet/core/install/linux) installed; choose a published release tag):

```dockerfile
ARG DNSMASQ_BASE_IMAGE=your-dnsmasq-image:tag
FROM ${DNSMASQ_BASE_IMAGE}
# Install unzip if not present
RUN apt-get update && apt-get install -y --no-install-recommends unzip curl ca-certificates && rm -rf /var/lib/apt/lists/*

# Download and extract the release for linux-x64 (or match your base image: linux-musl-x64 for Alpine, etc.)
ARG RID=linux-x64
ARG VERSION=v0.0.11
ARG RELEASE_BASE_URL=https://github.com/alexhopeoconnor/dnsmasq-webui/releases/download
RUN curl -fsSL "${RELEASE_BASE_URL}/${VERSION}/dnsmasq-webui-${RID}.zip" -o /tmp/app.zip \
  && unzip -o /tmp/app.zip -d /app && rm /tmp/app.zip

WORKDIR /app
# Containers need an all-interface listener; keep the host port mapping local unless a proxy/auth boundary is in place.
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

# Self-contained publishes run their executable; no dotnet command is needed.
RUN printf '%s\n' '#!/bin/sh' \
    'if [ -n "${DNSMASQ_CONF:-}" ]; then dnsmasq -k --conf-file="$DNSMASQ_CONF" & fi' \
    'exec /app/DnsmasqWebUI "$@"' > /app/entrypoint.sh \
    && chmod +x /app/entrypoint.sh
ENTRYPOINT ["/app/entrypoint.sh"]
HEALTHCHECK --interval=30s --timeout=5s --retries=3 \
  CMD curl -fsS http://localhost:8080/healthz/ready || exit 1
```

Set `Dnsmasq__MainConfigPath`, `Dnsmasq__RestartCommand`, and other options via environment variables or an `appsettings.json` in `/app`. Mount your config dir and expose 8080. The image includes a **HEALTHCHECK** that calls `GET /healthz/ready`; orchestration (e.g. Kubernetes readiness probe, or Compose `depends_on: condition: service_healthy`) can use the same endpoint.

**Config summary for containers:**

| Env var | Example | Purpose |
|--------|--------|--------|
| `DNSMASQ_CONF` | `/data/dnsmasq.conf` | Path used by entrypoint to start dnsmasq (optional) |
| `Dnsmasq__MainConfigPath` | `/data/dnsmasq.conf` | Main dnsmasq config path (required) |
| `Dnsmasq__RestartCommand` | `/app/restart-dnsmasq.sh` | Required for app-managed `.conf` changes and startup overlay attachment; must make dnsmasq re-read `.conf` includes. The bundled container helper validates first and retries while a previous daemon releases its listener. |
| `Dnsmasq__ReloadCommand` | `pkill -HUP -x dnsmasq` | Optional lightweight reload for hosts data only; HUP does not re-read a newly added `conf-file=` include. |
| `Dnsmasq__StatusShowCommand` | `/app/dnsmasq-status.sh` | Optional status output (e.g. our script in test harness) |
| `Dnsmasq__MinimumVersion` | `2.91` | Minimum dnsmasq version (optional; default 2.91). Set `Dnsmasq__EnforceMinimumVersion=false` to allow older versions. |
| `ASPNETCORE_URLS` | `http://+:8080` | Container listener; use `http://127.0.0.1:8080` for a host install unless deliberately publishing it behind a trusted boundary. |

**Readiness:** `GET http://localhost:8080/healthz/ready` returns JSON `{"status":"ok"}` when dnsmasq version meets the minimum and (if `StatusCommand` is set) dnsmasq is running. Use this for Kubernetes readiness probes, Docker HEALTHCHECK, or load balancer health checks.

See [Configuration](#configuration) for all options.

<!-- SUGGESTED SCREENSHOT: EXAMPLE DOCKERFILE SNIPPET OR DOCKER RUN COMMAND SHOWING DNSMASQ + APP IN ONE CONTAINER -->

---

## Configuration

The app is configured via **appsettings.json**, **environment variables**, and **command-line arguments**. Later sources override earlier ones (e.g. CLI overrides env over appsettings).

**Required:** Set at least the main dnsmasq config path.

| Source | Example |
|--------|--------|
| **Environment** | `Dnsmasq__MainConfigPath=/etc/dnsmasq.conf` |
| **appsettings.json** | `"Dnsmasq": { "MainConfigPath": "/etc/dnsmasq.conf" }` |
| **CLI** | `--Dnsmasq:MainConfigPath=/etc/dnsmasq.conf` |

**Dnsmasq options** (use `Dnsmasq__` prefix for env, `Dnsmasq:` section in JSON, `--Dnsmasq:OptionName=value` for CLI):

| Option | Description | Example |
|--------|-------------|---------|
| `MainConfigPath` | Path to main dnsmasq config (required) | `/etc/dnsmasq.conf` |
| `ManagedFileName` | Filename of the managed config file the app writes | `zz-dnsmasq-webui.conf` |
| `ManagedHostsFileName` | Filename of the managed hosts file the app writes | `zz-dnsmasq-webui.hosts` |
| `SystemHostsPath` | Optional path to system hosts (read-only in UI) | `/etc/hosts` |
| `RestartCommand` | Required for app-managed `.conf` changes and startup overlay attachment; must re-read `.conf` includes | `systemctl restart dnsmasq` |
| `ReloadCommand` | Optional lightweight command for managed Hosts-only changes; never a fallback for `.conf` changes | `pkill -HUP -x dnsmasq` |
| `RecoveryTimeoutSeconds` | Bounded fresh timeout used to restore snapshots after a failed/cancelled write, validation, or apply | `30` |
| `StatusCommand` | Optional: check if dnsmasq is running | `pgrep -x dnsmasq` |
| `StatusShowCommand` | Optional: full status output (e.g. systemctl status) | `systemctl status dnsmasq --no-pager` |
| `LogsCommand` | Optional: recent logs (e.g. journalctl) | `journalctl -u dnsmasq -n 100 --no-pager` |
| `VersionCommand` | Command to probe dnsmasq version (used for minimum-version check and UI display) | `dnsmasq --version` |
| `MinimumVersion` | Minimum dnsmasq version required (e.g. 2.91). Some options need newer dnsmasq. | `2.91` |
| `EnforceMinimumVersion` | If true, app fails to start when version probe fails or version is below minimum. If false, only save and readiness checks enforce. | `true` |

**Application options** (use `Application__` prefix for env, `Application` section in JSON):

| Option | Description | Example |
|--------|-------------|---------|
| `ApplicationTitle` | Title shown in the sidebar brand and browser tab (default: "Local DNS") | `"ApplicationTitle": "My DNS"` or `Application__ApplicationTitle=My DNS` |
| `PathBase` | Optional public reverse-proxy prefix; assets, downloads and Blazor routes are emitted below it | `Application__PathBase=/dns` |

**Host / URLs:** Host services installed by this project default to `http://127.0.0.1:8080`; the development launch profiles also use localhost. Override that explicitly with `ASPNETCORE_URLS` or `--urls`, for example `ASPNETCORE_URLS=http://127.0.0.1:8080`. `http://0.0.0.0:8080` deliberately publishes on all host interfaces and should only be used behind a separate network and authentication boundary. Containers are different: use `http://+:8080` inside the container, then control host exposure with the Docker port mapping.

Place `appsettings.json` in the same directory as the executable (or use the default project paths when running with `dotnet run`). You can override any option via environment variables using the `Dnsmasq__` prefix (e.g. `Dnsmasq__MainConfigPath=/path/to/dnsmasq.conf`). To use the repo test config:

```bash
Dnsmasq__MainConfigPath=/path/to/dnsmasq-webui/testdata/dnsmasq-test.conf dnsmasq-webui
```

The app adds its managed `conf-file=` include as the final line of the main config when necessary. dnsmasq does not re-read `.conf` topology on SIGHUP, so `RestartCommand` is required before the app will attach the overlay at startup or save managed configuration changes. If it is missing, the app leaves the files unchanged and reports an actionable error; it never treats `ReloadCommand`/SIGHUP as a configuration restart. Managed Hosts-only changes may use `ReloadCommand`, or a configured restart when no lightweight reload is available. If a configured apply fails, the app restores the startup files it changed, attempts to reapply the previous state with the same operation, then stops the app rather than presenting an unapplied effective configuration.

---

## Scripts

All scripts live under `scripts/` and are intended for Linux (WSL may work but is untested).

### scripts/install.sh

**Purpose:** Download and install dnsmasq-webui from a GitHub release for the current OS/arch (RID). Supports install, **update** (reinstall latest to default dir), switch-release (re-run with same `--dir` and different `--version`), and **uninstall** (remove services and symlinks; use `--purge` to also remove the install directory). Default install is user-writable (~/.local/share/dnsmasq-webui) with an optional symlink so you can run `dnsmasq-webui` from the terminal; use `--system` for a system-wide install to /opt (requires sudo). Use `--service` to install a systemd unit (user service without sudo, or system service with `--system`); only supported on systemd-based systems. Existing service units and their enabled/running state are preserved. Remove an old installation’s unit explicitly before switching service types.

**Usage:** `./scripts/install.sh [OPTIONS]`

**Binding-default regression check:** `./scripts/test-install-defaults.sh` verifies the host loopback default, explicit URL overrides, local test-harness publishing, and the container listener setting without downloading or installing anything.

**Options:**

| Option | Description |
|--------|-------------|
| `--list` | List available releases (tag, name, published_at) and exit. |
| `--version TAG` | Install from release TAG (e.g. v1.0.0). Default: latest. |
| `--update` | Reinstall latest into the default user directory (~/.local/share/dnsmasq-webui). |
| `--dir DIR` | Install into DIR instead of default. |
| `--system` | Install to /opt/dnsmasq-webui and symlink /usr/local/bin/dnsmasq-webui. Requires root (run with sudo). |
| `--service` | Install a systemd unit so the app runs as a service. With `--system`: system unit (requires root, starts at boot). Without: user unit (no sudo, starts at login). Preserves existing unit state; service-type switching is explicit. Only on systemd-based systems. |
| `--set KEY=VALUE` | Set an env var for the app at install (e.g. `Application__ApplicationTitle=Tree DNS`, `ASPNETCORE_URLS=http://127.0.0.1:8080`). Multiple allowed. Written to the service env file or install-dir `dnsmasq-webui.env` for manual runs. With sudo, prefer `--set` (env is not passed by default). |
| Env `DNSMASQ_WEBUI_*` | Any env var starting with `DNSMASQ_WEBUI_` is passed through (e.g. `DNSMASQ_WEBUI_Application__ApplicationTitle=Tree DNS`). For system install with sudo use `--set` or `sudo -E`. |
| `--uninstall` | Remove systemd units and symlinks (user and, if root, system). Does not remove the install directory. |
| `--purge` | With `--uninstall` only: also remove the install directory. Use `--dir DIR` or `--system` to target a specific location. Errors if used without `--uninstall`. |
| `-h`, `-?`, `--help` | Show help. |

Invalid combinations (script errors with a clear message): `--purge` without `--uninstall`; `--uninstall` with `--version`, `--update`, or `--service`; `--list` with install/uninstall options.

**How to use the script**

1. **Run one command to get a runnable binary for your OS/arch** (no repo or build choice needed).  
   Script detects RID and default repo (or git origin), downloads the matching zip, extracts it, and creates a symlink when possible.  
   **Commands:** `curl -sSL https://raw.githubusercontent.com/alexhopeoconnor/dnsmasq-webui/master/scripts/install.sh | sh` or `./scripts/install.sh`

2. **Install into your home directory by default** (no root).  
   Default is `~/.local/share/dnsmasq-webui`; symlink in `~/.local/bin` if writable.  
   **Command:** `./scripts/install.sh`

3. **Install to /opt and have `dnsmasq-webui` in PATH for all users.**  
   Script requires root, then installs to `/opt/dnsmasq-webui` and symlinks `/usr/local/bin/dnsmasq-webui`.  
   **Command:** `sudo ./scripts/install.sh --system`

4. **Install a systemd unit that starts at boot** so the UI runs as a service.  
   Script checks root and systemd, then creates/enables a new system unit or preserves an existing unit’s state.
   **Command:** `sudo ./scripts/install.sh --system --service`

5. **Install a user systemd unit (no sudo)** that starts when you log in.  
   Script creates/enables a new user unit and preserves an existing user unit’s state. Another installation’s unit is left intact.
   **Command:** `./scripts/install.sh --service`

6. **Upgrade your existing install to the latest release** without changing where it is installed.  
   `--update` keeps your current target (default dir, `--dir`, or `--system`) and installs latest there.  
   **Commands:** `./scripts/install.sh --update` or `sudo ./scripts/install.sh --update --system` or `./scripts/install.sh --update --dir /path`

7. **Switch from user service to system service (or the other way)** after explicitly removing the old unit.
   Stop/remove the previous unit first; installing one service type does not remove another type.
   **Commands:** `sudo ./scripts/install.sh --system --service` (user to system) or `./scripts/install.sh --service` (system to user; run `sudo ./scripts/install.sh --uninstall` first if you had a system unit).

8. **Uninstall cleanly:** remove services and symlinks, and optionally delete the install directory.  
   `--uninstall` removes units and symlinks; `--purge` also removes one install dir, and you must say which (default, `--dir`, or `--system`).  
   **Commands:** `./scripts/install.sh --uninstall`, `./scripts/install.sh --uninstall --purge`, `sudo ./scripts/install.sh --uninstall --purge --system`, or `./scripts/install.sh --uninstall --purge --dir /path`

9. **List available releases** to choose which version to install.  
   Script lists release tags and dates; list-only mode cannot be combined with install/uninstall so you do not accidentally change the system.  
   **Command:** `./scripts/install.sh --list`

10. **Install a specific release tag** (e.g. an older or pinned version) instead of latest.  
    Script fetches that tag's release and the asset for your RID. If no asset matches your OS/arch it errors and prints the asset names so you can pick another tag or report a missing build.  
    **Command:** `./scripts/install.sh --version v1.0.0`

**Examples:**

```bash
# Install latest
./scripts/install.sh

# Update to latest release
./scripts/install.sh --update

# Install a specific version to default dir
./scripts/install.sh --version v1.0.0

# System-wide install (requires sudo)
sudo ./scripts/install.sh --system

# Install + systemd service (user service: no sudo; system service: starts at boot)
./scripts/install.sh --service
sudo ./scripts/install.sh --system --service

# Uninstall (services + symlinks only; add --purge to remove install dir)
./scripts/install.sh --uninstall
./scripts/install.sh --uninstall --purge
sudo ./scripts/install.sh --uninstall --purge --system

# Install to custom dir
./scripts/install.sh --dir /opt/dnsmasq-webui

# Switch to another supported release (staged, preserving configuration)
./scripts/install.sh --dir ~/.local/share/dnsmasq-webui --version v0.9.0

# List releases
./scripts/install.sh --list
```

**How the script works and avoids mistakes**

1. **Modes are exclusive**  
   The script does one of: list releases, uninstall, or install (including update/switch-release). It errors if you mix modes, e.g. `--uninstall` with `--update` or `--service`, or `--list` with install/uninstall options. `--purge` is only valid with `--uninstall`; using `--purge` alone errors.

2. **Privilege checks**  
   `--system` (install to /opt and system-wide symlink) and `--system --service` (system systemd unit) require root. The script checks `id -u` and exits with a clear message (“Run with sudo: sudo $0 --system”) instead of failing partway. Uninstall with `--purge --system` also requires root and is checked before removing anything.

3. **Service state**
   An existing unit retains local customizations and enabled state. If its working directory matches the selected installation and it was running, the installer stops it only after candidate validation and restarts it after activation. A previously stopped UI stays stopped. Switching between user and system units requires explicitly removing the old unit.

4. **Update and target dir**  
   `--update` means “reinstall latest.” If you also pass `--dir DIR` or `--system`, that target is used (e.g. `--update --dir /opt/foo` or `sudo ./install.sh --update --system`). So upgrade-in-place is predictable and you don’t overwrite a different install.

5. **Uninstall is explicit**  
   `--uninstall` removes only systemd units and symlinks unless you add `--purge`. With `--purge`, you must say *which* install to remove: default user dir (no extra flags), `--dir DIR`, or `--system` for /opt. That avoids accidentally deleting the wrong directory.

6. **Repo and release**  
   If no asset matches your OS/arch (RID), the script prints the available asset names so you can pick a different release or report a missing build.

7. **Dependencies**  
   The script requires `curl`, `jq`, Info-ZIP `unzip`, and standard Linux `timeout`/`stat` utilities. It checks for `jq` before calling the GitHub API and errors with an install hint. `--service` requires `systemctl` (systemd) and errors on non-systemd systems instead of writing a unit that won’t be used.

---

### scripts/publish-self-contained.sh

**Purpose:** Build a self-contained folder publish for Linux (no single-file). Used locally or in CI to produce the binaries that get zipped and attached to releases. Auto-detects RID when not specified.

**Usage:** `./scripts/publish-self-contained.sh [OPTIONS] [RID]`

**Options:**

| Option | Description |
|--------|-------------|
| `--trim` | Experimental trimming (can break Blazor routing). Restores linker dependencies into a temporary lock file; release builds use the untrimmed checked-in lock. |
| `--no-clean` | Skip clean before publish (faster; use only if same RID and options as last run). |
| `-h`, `-?`, `--help` | Show help. |

**RID:** Optional. If omitted, script picks one from `/etc/os-release` and `uname -m` (e.g. Ubuntu 24.04 → `linux-x64`, Alpine → `linux-musl-x64`, else `linux-x64` / `linux-arm64`). The four release RIDs are `linux-x64`, `linux-arm64`, `linux-musl-x64`, and `linux-musl-arm64`; 32-bit ARM is rejected clearly rather than requesting a nonexistent asset.

**Examples:**

```bash
# Publish for current machine (auto-detect RID)
./scripts/publish-self-contained.sh

# Publish for a specific RID
./scripts/publish-self-contained.sh linux-x64
./scripts/publish-self-contained.sh linux-arm64
./scripts/publish-self-contained.sh linux-musl-x64

# Smaller build (not recommended for Blazor)
./scripts/publish-self-contained.sh --trim linux-x64

# Skip clean for a faster rebuild
./scripts/publish-self-contained.sh --no-clean linux-x64
```

**Output:** `src/DnsmasqWebUI/bin/Release/net10.0/<RID>/publish/`

Generated release files are readable and their directories traversable by the service account, independently of the build umask. The publisher adjusts only its generated payload; it does not change source configuration or package-cache permissions. Package verification runs the side-effect-free `--version` command as an unprivileged user, including when checking an extracted archive.

---

### scripts/prepare-test-mount.sh

**Purpose:** Prepare the testdata mount and optionally start or stop the Docker test harness (app + dnsmasq + DHCP clients). Syncs a source dir (default: `testdata`) into a mount dir (default: `testdata-mount`), then runs `docker compose -f docker-compose.test.yml up -d` (or only prepares the mount with `--prepare-only`). Fixture sync skips `leases` and app-managed filenames (`zz-dnsmasq-webui.conf`, `zz-dnsmasq-webui.hosts`) so rebuilds keep DHCP state and UI-written files unless you pass `--clear` or `--reset-managed`. To keep clear/tidy safe, a custom mount must be inside this checkout, `/tmp`, or `/var/tmp`; source, checkout, home, and system directories are rejected. By default the script resolves and uses the **latest stable upstream dnsmasq version** when building images; you can pin a specific version (or use the distro package) for compatibility testing.

**Usage:** `./scripts/prepare-test-mount.sh [OPTIONS] [--]`

**Options:**

| Option | Description |
|--------|-------------|
| `--source DIR` | Source to copy from (default: `testdata`). |
| `--mount DIR` | Target mount directory (default: `testdata-mount`). Compose uses `TESTDATA_MOUNT`; script exports it when you use `--mount`. |
| `--dnsmasq-version V` | Dnsmasq version for the harness image: `latest` (default), `distro`, or an exact upstream version like `2.91`. |
| `--clear` | Clear the mount dir completely before sync for a clean run. Default: preserve existing contents and sync over them. |
| `--reset-managed` | After sync, remove `*dnsmasq-webui*.conf` and `*dnsmasq-webui*.hosts` under the mount so the app recreates them; leaves leases and other files. |
| `--prepare-only` | Only prepare the mount; do not run docker compose. |
| `--build` | Pass `--build` to docker compose (rebuild images). Default: use existing images. |
| `--no-cache-build` | Run `docker compose build --pull --no-cache` before start. Use to force a fresh image build and refresh the resolved latest dnsmasq version. |
| `--no-build` | Do not rebuild (default). |
| `--recreate` | Pass `--force-recreate` to docker compose. |
| `--stop` | Stop the harness: `docker compose down` (no prepare, no start). |
| `--tidy` | Stop the harness and clear the mount directory. |
| `-h`, `-?`, `--help` | Show help. |

**Examples:**

```bash
# Default: preserve mount (fixtures sync over; managed conf/hosts and leases kept), start (no image rebuild)
./scripts/prepare-test-mount.sh

# Rebuild images then start (mount state preserved unless you pass --clear or --reset-managed)
./scripts/prepare-test-mount.sh --build

# Force a fresh image build with no Docker build cache
./scripts/prepare-test-mount.sh --no-cache-build

# Rebuild with a specific dnsmasq version
./scripts/prepare-test-mount.sh --dnsmasq-version 2.91 --build

# Use the distro package instead of an upstream build
./scripts/prepare-test-mount.sh --dnsmasq-version distro --build

# Only prepare the mount; start manually later
./scripts/prepare-test-mount.sh --prepare-only
# Then use the version printed by the script, e.g.:
# TESTDATA_MOUNT=./testdata-mount DNSMASQ_VERSION=<resolved-version> docker compose -f docker-compose.test.yml up -d

# Fresh managed config/hosts after a rebuild (fixtures still synced; leases kept)
./scripts/prepare-test-mount.sh --reset-managed --build

# Stop the harness
./scripts/prepare-test-mount.sh --stop

# Stop and clear the mount for a clean next run
./scripts/prepare-test-mount.sh --tidy
```

---

### scripts/smoke-test-harness.sh

**Purpose:** Run an isolated Docker end-to-end smoke test. It creates a temporary mount and Compose project, seeds a managed config/hosts overlay before dnsmasq starts, then verifies the startup restart made it live through real DNS queries. It also checks the API config load order, effective managed overlay, and Hosts source inventory. It never changes `testdata-mount` or the normal harness project.

**Usage:** `./scripts/smoke-test-harness.sh [--dnsmasq-version VERSION] [--dnsmasq-features default|dnssec-nftset] [--app-umask 0077] [--fresh-managed-hosts] [--timeout SECONDS] [--keep]`

```bash
# Build the current checkout and run the full isolated smoke test
./scripts/smoke-test-harness.sh

# Fixed minimum and current regression targets
./scripts/smoke-test-harness.sh --dnsmasq-version 2.91
./scripts/smoke-test-harness.sh --dnsmasq-version 2.93 --dnsmasq-features dnssec-nftset

# Report the distro package and verify minimum-version enforcement
./scripts/smoke-test-harness.sh --dnsmasq-version distro

# Explicit discovery: resolve and report the latest upstream version
./scripts/smoke-test-harness.sh --dnsmasq-version latest

# Retain the temporary project/mount for debugging
./scripts/smoke-test-harness.sh --keep

# Prove startup creates a new readable Hosts file while the application itself
# runs with a restrictive umask (not merely the caller shell)
./scripts/smoke-test-harness.sh --app-umask 0077 --fresh-managed-hosts
```

For temporary interactive testing, use `./scripts/smoke-test-harness.sh --dnsmasq-version 2.93 --keep` and open the printed loopback URL. This runs the full fixture, real dnsmasq, and DHCP clients using an automatically allocated port and bridge network. UI changes live only in the reported temporary mount. The command prints a matching cleanup command, for example:

```bash
./scripts/cleanup-test-harness.sh /tmp/dnsmasq-webui-smoke.ABC123 dnsmasq-webui-smoke-12345
```

Use the actual mount and project printed by your run. Cleanup removes that project's containers, network, image tag and temporary data, including private backup files owned by the container. Shared Docker image layers and build cache remain reusable; the ordinary `testdata-mount` and other projects remain intact. Cleanup reports failures and can be retried. The normal harness's `--tidy`, `--clear`, and `--reset-managed` also report permission failures instead of claiming a partial deletion succeeded.

Keep that cleanup command even if the temporary directory disappears: cleanup discovers the project's Docker resources independently of the directory. It checks ownership and refuses ambiguous resources or networks with foreign endpoints. Docker connection or inspection failures are reported as incomplete cleanup. Temporary files under `/tmp` are not durable storage; export any test edits you want to keep before cleaning up, replacing the fixture, or rebooting.

---

### Browser-to-DNS acceptance tests

Run the Playwright workflows against a fresh, disposable real-dnsmasq fixture:

```bash
./scripts/run-browser-tests.sh --dnsmasq-version 2.93
```

The runner is deliberately separate from the normal solution test run. It creates a unique
`/tmp/dnsmasq-webui-smoke.*` mount and Compose project, refuses `TESTDATA_MOUNT`, tests both the
direct application URL and authenticated reverse proxy paths at `/` and `/dns/`, and removes only that
temporary fixture by default. It verifies managed Hosts, configuration restart, cross-page staged
DNS/DHCP/Hosts saving, stale-draft conflict handling, rollback after a controlled failed apply,
failed manual-restore recovery to the immediately preceding file metadata and DNS answers,
Retry recovery, navigation protection, every advanced record template by mouse and keyboard,
both live log panels, persisted settings, and actual downloads. Use `--keep` to retain the
isolated fixture and inspect its reported project, mount, and rendered Compose file.

The standalone project is intentionally outside `DnsmasqWebUI.sln`; after dependency lock files
have been restored, the runner uses locked restore, builds it, installs Chromium, and collects
TRX, traces, screenshots, Compose logs, and managed-file metadata in `artifacts/browser/`.
Each test invocation also records its source commit/tree, before/after cleanliness,
command, tool versions and exit status. A filtered run is useful development evidence;
it does not establish complete browser acceptance for a candidate.

---

### scripts/dnsmasq-status.sh

**Purpose:** Simulates `systemctl status dnsmasq`-style output when run inside a container that has no systemd. Used by the test harness (and any similar setup) so the Dnsmasq page can show a status block. Uses `pgrep`/`ps` to show dnsmasq process info. No arguments.

**Usage:** Invoked by the app when `Dnsmasq__StatusShowCommand` points at this script (e.g. in `docker-compose.test.yml`).

---

### scripts/entrypoint.sh

**Purpose:** Container entrypoint when the app and dnsmasq run in the same container. If `DNSMASQ_CONF` is set, starts dnsmasq in the background with that config file; then exec’s the app (`dotnet DnsmasqWebUI.dll`). Used by this repo’s Dockerfile and by the test harness.

**Usage:** Set `DNSMASQ_CONF` to the path of the dnsmasq config file inside the container (e.g. `/data/dnsmasq-test.conf`). No CLI arguments.

---

### scripts/extract-option-help.sh

**Purpose:** Fetch the dnsmasq man page HTML and extract per-option help fragments into `src/DnsmasqWebUI/wwwroot/option-help/*.html`. The Effective Config UI loads these when the user clicks an option label (tooltip is from code; full help is from these files). Requires Docker (uses a temporary `python:3-slim` container). When adding new options to the UI, add the option key to the script’s `OPTION_KEYS` list (keep in sync with `EffectiveConfigSections` / `DnsmasqOptionTooltips`), then run this script so help is available for the new option (if it exists in the man page).

**Usage:** `./scripts/extract-option-help.sh [--url URL] [--output-dir DIR]`

| Option | Description |
|--------|-------------|
| `--url URL` | Man page URL (default: https://thekelleys.org.uk/dnsmasq/docs/dnsmasq-man.html). |
| `--output-dir DIR` | Output directory (default: `src/DnsmasqWebUI/wwwroot/option-help`). |

Run from the repo root. Writes one `.html` file per option that appears in the man page OPTIONS section; options in `OPTION_KEYS` but not in the man page are skipped.

<!-- SUGGESTED SCREENSHOT: TERMINAL WITH PREPARE-TEST-MOUNT.SH USAGE OR DOCKER COMPOSE UP OUTPUT -->

---

## Project structure and codebase overview

**Top-level:**

| Path | Description |
|------|-------------|
| `.github/workflows/` | GitHub Actions (e.g. release workflow: build on tag push, attach assets). |
| `scripts/` | Install, publish, test harness, entrypoint, and helper scripts. |
| `src/DnsmasqWebUI/` | Main ASP.NET Core Blazor app. |
| `src/DnsmasqWebUI.Tests/` | Unit tests. |
| `testdata/` | Fixtures and config for the Docker test harness. |
| `Dockerfile` | Multi-stage build: app + dnsmasq in one image. |
| `docker-compose.test.yml` | Test harness: app + dnsmasq + DHCP clients. |
| `DnsmasqWebUI.sln` | Solution file. |

**Codebase overview:**

- **Entry and config:** `Program.cs` wires the host; configuration (e.g. `Dnsmasq__*`) lives in `Models/Config/` (`DnsmasqOptions`, `ApplicationOptions`, `DnsmasqOptionsValidator`). Options are validated at startup.
- **Infrastructure:** Under `Infrastructure/`: **Client/** (HTTP API clients and `Abstractions/`), **Serialization/Parsers/** (Dnsmasq version/compile, DnsmasqConfig conf-line and include parsers, EffectiveConfig syntax helpers), **Services/** (caches, config/hosts/leases services, reload, hosted services; EffectiveConfig has Metadata, Rendering, Editing, Validation, Readonly), **Helpers/Config/** (file encoding for config/hosts), **Helpers/Http/** (HTTP helpers). A **managed** config file and optional managed hosts file are written by the app; the main config must include the managed file (e.g. via a final `conf-file=` line). Caches (`ConfigSetCache`, `HostsCache`) keep in-memory snapshots and refresh on file changes or staleness.
- **Models:** `Models/Config/` (options, validators, `DnsmasqConfLine`); `Models/Contracts/` (snapshots and DTOs such as `ConfigSetSnapshot`, `HostsSnapshot`, `ManagedConfigContent`, `ProcessRunResult`, `ReloadResult`); `Models/Dnsmasq/` (status, `SaveWithReloadResult`, and `EffectiveConfig/` for effective config and sources); `Models/Client/`, `Models/Dhcp/`, `Models/Hosts/` (UI and API DTOs).
- **API and UI:** `Controllers/` expose API endpoints; `Components/` contains Blazor Server components for config editor, hosts, DHCP, Dnsmasq status, and app settings. Static assets in `wwwroot/`.
- **Tests:** `DnsmasqWebUI.Tests` contains unit tests organised to mirror the main project: `Serialization/Parsers/` (Dnsmasq, DnsmasqConfig), `Services/Dnsmasq/Config/`, `Services/EffectiveConfig/`, `Models/`, and `Helpers/` (TestDataHelper). Run with `dotnet test`.

<!-- SUGGESTED SCREENSHOT: SOLUTION EXPLORER OR FOLDER TREE OF SRC/ -->

---

## Development and test harness

**Prerequisites:** .NET 10 SDK 10.0.404 (pinned in `global.json`; latest patch within that feature band is allowed) and runtime 10.0.15. Docker (and Docker Compose) for the test harness.

**Build and run locally:**

```bash
cd src/DnsmasqWebUI
dotnet run
```

Use `appsettings.json` or launch settings to set `Dnsmasq__MainConfigPath` and other options for your environment.

**Test harness:** Run the app and dnsmasq (plus DHCP clients) in Docker against a mounted testdata directory so you can develop and test without touching system dnsmasq.

1. From the repo root, run:
   ```bash
   ./scripts/prepare-test-mount.sh
   ```
   This syncs `testdata/` into the mount (preserving existing managed config, hosts, and `leases` unless you use `--clear` or `--reset-managed`), then starts the stack with `docker-compose.test.yml`. Use `--prepare-only` to only prepare the mount, then start compose manually; use `--build` after changing the app or Dockerfile.

2. Open the UI (e.g. http://localhost:8080). The app and dnsmasq use the mounted config; you can edit config/hosts in the UI and trigger reload.

3. Stop: `./scripts/prepare-test-mount.sh --stop`. Clean mount for next run: `./scripts/prepare-test-mount.sh --tidy`.

For a disposable end-to-end verification (including that a managed overlay is live in dnsmasq immediately after startup), run `./scripts/smoke-test-harness.sh`. It uses a separate Compose project and temporary mount, then removes both by default.

**Unit tests:**

```bash
dotnet test
```

Run from the repo root or the solution path. Tests do not require Docker. Dependency lock files are checked in and `NuGet.Config` selects the public NuGet feed; use `dotnet restore --locked-mode` to verify them. Update lock files deliberately when changing package references.

Delivery regressions run without systemd or live DNS:

```bash
./scripts/test-shell.sh
TEST_SHELL=/bin/dash ./scripts/test-shell.sh
```

Real systemd upgrade and rollback acceptance is a separate opt-in VM check:
[`testdata/installer-systemd/README.md`](testdata/installer-systemd/README.md).
It uses genuine old and candidate binaries, a local release-download fixture, real
systemd service state and startup receipts, and DNS confined to the guest. The guest
script refuses ordinary host execution. Its evidence is distinct from the default
mocked shell tests; running those tests alone does not verify systemd integration.

`./scripts/test-cleanup-test-harness-docker.sh` separately verifies cleanup with
new disposable Docker resources, including a mount removed before cleanup and an
unrelated tag sharing the fixture image. It does not target a retained interactive
deployment or the ordinary harness.

CI runs the Release tests and shell checks under dash and BusyBox ash. Its DNS matrix uses pinned 2.91 and 2.93 source builds, a 2.93 DNSSEC/nftset build, and the distro package. A distro package below 2.91 must be rejected rather than silently bypassing the minimum version. The feature fixture checks compiled support and configuration syntax; it does not validate an external DNSSEC trust chain or change host nftables rules. Smoke fixtures explicitly set readable permissions and run the **container application process** with umask `0077`.

The manual **Validate** workflow also provides a latest-upstream discovery run and records the resolved version. Pull requests, branch pushes and release tags use the same reusable package verification workflow. Release publication depends on validation and the package gate, checks all four expected archives, and publishes `SHA256SUMS`. `scripts/verify-publish.sh RID PUBLISH_DIR [VERSION]` checks payload completeness and the pinned framework versions, then runs the bounded `--version` probe in a matching glibc/musl container. It requires a Docker host of the matching native architecture. Arm64 jobs use GitHub's native `ubuntu-24.04-arm` runners. This checks the packaged runtime with native dependencies (including ICU); full UI/DNS integration runs in the separate browser fixture. GitHub workflows run only after the changes are pushed.

The **Manual release readiness (no publication)** workflow calls those same validation
and packaging prerequisites, then records a read-only gate marker. Its default-off
`simulate_failure` input deliberately fails the shared required validation job: packaging
and the marker must be skipped, and the overall run remains failed. This exercise never
creates a release or tag. Publication remains exclusive to the release tag workflow.
Local workflow checks establish syntax and dependency structure; a recorded GitHub run
is required to establish the remote gate's actual outcome.

For a local command with source provenance and its original exit status, use:

```bash
./scripts/record-verification-context.sh \
  --artifacts artifacts/verification --check unit-tests \
  --output artifacts/tests -- \
  dotnet test DnsmasqWebUI.sln -c Release --logger trx \
    --results-directory artifacts/tests
```

The helper records dirty source honestly and refuses nested invocation. The browser
runner already records its test invocations, so run it directly. Do not pass credentials
in recorded command arguments. Preserve historical reports when replacing acceptance
evidence: the original environment reconstruction and retrospective defect reproductions
remain historical qualifications, regardless of later successful runs.

<!-- SUGGESTED SCREENSHOT: BROWSER SHOWING UI AGAINST TEST HARNESS -->

<!-- SUGGESTED SCREENSHOT: TERMINAL WITH PREPARE-TEST-MOUNT.SH AND DOCKER COMPOSE UP -->

---

## License

This project is licensed under the **MIT License**. See [LICENSE](LICENSE) for the full text.

**dnsmasq** (the DNS/DHCP server this UI manages) is licensed under the **GNU GPL v2 or v3** (see [dnsmasq](https://thekelleys.org.uk/dnsmasq/doc.html)); this project is independent and does not include dnsmasq code.

To add or change the repository license (e.g. with GitHub CLI): `gh repo license view MIT > LICENSE` (or use the GitHub web UI: Add file → Create new file → Choose a license template).

---

## Disclaimer

This codebase was developed with the help of AI-assisted tooling (including LLM-based development tools). No warranty is provided. See the [LICENSE](LICENSE) for terms.
