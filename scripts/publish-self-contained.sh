#!/usr/bin/env sh
# Build a self-contained folder publish for Linux (no single-file; folder is recommended
# for ASP.NET Core). Copy the publish directory to the target host and run the binary.
#
# Platform auto-detection: if you do not pass a RID, the script picks one from /etc/os-release
# and uname -m. We use generic linux-* (glibc) or linux-musl-* (Alpine). Trimming is off by default because PublishTrimmed
# can cause Blazor routing/404 issues. The script cleans the target RID before publish
# so previous artefacts (e.g. from a different --trim or RID) cannot pollute the build.
set -e

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
PROJECT="$REPO_ROOT/src/DnsmasqWebUI/DnsmasqWebUI.csproj"

# .NET 10 uses portable RIDs, including on Ubuntu.
VALID_RIDS="linux-x64 linux-arm64 linux-musl-x64 linux-musl-arm64"
TRIM=false
CLEAN=true
RID=""
AUTO_RID=false
TRIM_LOCK_DIR=""
trap '[ -z "$TRIM_LOCK_DIR" ] || rm -rf "$TRIM_LOCK_DIR"' 0
trap 'exit 1' HUP INT TERM

# Detect architecture: x86_64/amd64 -> x64, aarch64 -> arm64. 32-bit ARM is
# detected explicitly so it receives a clear unsupported-platform error.
detect_arch() {
  case "$(uname -m)" in
    x86_64|amd64) echo "x64" ;;
    aarch64|arm64) echo "arm64" ;;
    armv7l|armhf) echo "arm32" ;;
    *) echo "x64" ;;
  esac
}

# Alpine uses musl. Other Linux distributions use portable glibc RIDs.
default_rid() {
  local arch
  arch="$(detect_arch)"
  if [ -f /etc/os-release ]; then
    . /etc/os-release
    case "${ID:-}" in
      alpine)
        case "$arch" in
          x64) echo "linux-musl-x64"; return ;;
          arm64) echo "linux-musl-arm64"; return ;;
          *) echo "linux-musl-x64"; return ;;
        esac ;;
    esac
  fi
  case "$arch" in
    arm64) echo "linux-arm64" ;;
    arm32)
      echo "Error: 32-bit ARM is not a supported release RID. Use a 64-bit OS/image (linux-arm64)." >&2
      return 1
      ;;
    *) echo "linux-x64" ;;
  esac
}

# Optional version override (e.g. v0.0.4 from CI tag). When set, passed to dotnet publish for assembly metadata.
VERSION_OVERRIDE=""

run_dotnet_with_version() {
  if [ -n "$VERSION_OVERRIDE" ]; then
    "$@" "-p:Version=$VERSION_OVERRIDE" "-p:InformationalVersion=$VERSION_OVERRIDE"
  else
    "$@"
  fi
}

# Generated self-contained payloads must be readable and traversable by a non-root service
# account regardless of the builder's umask or NuGet/runtime cache modes. Only the designated
# publish directory is changed. Symbolic links and files with multiple hard links are rejected
# before chmod so a shared cache/source inode can never be widened through the output. Reflink
# copies have independent inodes and modes, so they are safe.
normalize_publish_permissions() {
  publish_dir=$1
  [ ! -L "$publish_dir" ] || {
    echo "Error: publish output is a symbolic link; refusing to normalize: $publish_dir" >&2
    return 1
  }
  symlinks=$(find "$publish_dir" -type l -print)
  if [ -n "$symlinks" ]; then
    echo "Error: generated publish output contains symbolic links; refusing to normalize a non-private payload:" >&2
    printf '%s\n' "$symlinks" >&2
    return 1
  fi
  hard_links=$(find "$publish_dir" -type f -links +1 -print)
  if [ -n "$hard_links" ]; then
    echo "Error: generated publish output contains hard-linked files; refusing to change shared inode permissions:" >&2
    printf '%s\n' "$hard_links" >&2
    return 1
  fi
  [ -f "$publish_dir/DnsmasqWebUI" ] || {
    echo "Error: generated publish output is missing the DnsmasqWebUI apphost." >&2
    return 1
  }

  find "$publish_dir" -type d -exec chmod 0755 {} +
  # Local/private configuration must never be widened if it accidentally reaches output.
  find "$publish_dir" -type f \
    ! -name 'appsettings.Local.json' \
    ! -name 'appsettings.local.json' \
    ! -name 'appsettings.Overrides.json' \
    ! -name 'appsettings.*.local.json' \
    ! -name '.env' \
    ! -name '.env.*' \
    -exec chmod 0644 {} +
  chmod 0755 "$publish_dir/DnsmasqWebUI"
  if [ -f "$publish_dir/createdump" ]; then
    chmod 0755 "$publish_dir/createdump"
  fi
}

while [ $# -gt 0 ]; do
  case "$1" in
    -h|-?|--help)
      echo "Usage: $0 [OPTIONS] [RID] [VERSION]"
      echo ""
      echo "Build a self-contained folder publish for Linux. If RID is omitted, the script"
      echo "auto-detects from the current OS and architecture (recommended on Ubuntu and Alpine)."
      echo "Pass options first, then RID, then optional VERSION (e.g. v0.0.4 from a release tag)."
      echo ""
      echo "Options:"
      echo "  --trim       Enable trimming (smaller output; can cause 404/routing issues with Blazor)"
      echo "  --no-clean   Skip clean before publish (faster; use only if same RID and options as last run)"
      echo "  -h, -?, --help  Show this help"
      echo ""
      echo "Supported RIDs:"
      echo "  Generic (glibc):"
      echo "    linux-x64       Most servers/desktops (Debian, Fedora, etc.)"
      echo "    linux-arm64     Raspberry Pi 4/5, aarch64"
      echo "  Alpine (musl):"
      echo "    linux-musl-x64  Alpine amd64"
      echo "    linux-musl-arm64 Alpine aarch64"
      echo ""
      echo "Output: src/DnsmasqWebUI/bin/Release/net10.0/<RID>/publish/"
      echo ""
      echo "Examples:"
      echo "  $0                          # Publish for current machine (auto-detect RID)"
      echo "  $0 linux-x64                # Publish for glibc amd64 (Debian, Ubuntu, etc.)"
      echo "  $0 linux-arm64              # Publish for Raspberry Pi 4/5 or other aarch64"
      echo "  $0 linux-musl-x64           # Publish for Alpine (e.g. Docker)"
      echo "  $0 --trim linux-x64         # Smaller build (not recommended for Blazor)"
      echo "  $0 --no-clean linux-x64     # Skip clean (faster; same RID/options as last run)"
      exit 0
      ;;
    --trim)
      TRIM=true
      shift
      ;;
    --no-clean)
      CLEAN=false
      shift
      ;;
    -*)
      echo "Error: unknown option $1" >&2
      echo "Use -h, -?, or --help for usage." >&2
      exit 1
      ;;
    *)
      RID="$1"
      shift
      if [ $# -gt 0 ] && [ -n "$1" ] && [ "${1#-}" = "$1" ]; then
        VERSION_OVERRIDE="$1"
        shift
      fi
      break
      ;;
  esac
done

if [ $# -gt 0 ]; then
  echo "Error: unexpected argument: $1" >&2
  echo "Use -h, -?, or --help for usage." >&2
  exit 1
fi

if [ -z "$RID" ]; then
  RID="$(default_rid)" || exit 1
  AUTO_RID=true
fi

case "$RID" in
  linux-x64|linux-arm64|linux-musl-x64|linux-musl-arm64) ;;
  *)
    echo "Unknown RID: $RID" >&2
    echo "Supported: $VALID_RIDS" >&2
    exit 1
    ;;
esac

if [ "$AUTO_RID" = true ]; then
  echo "Detected RID: $RID (override by passing a RID as argument)"
fi

# Clean first so previous publish artefacts (e.g. different --trim or stale obj) cannot pollute this build.
# Use -c Release only (no -r) so clean does not require the RID in project.assets.json.
if [ "$CLEAN" = true ]; then
  echo "Cleaning Release..."
  dotnet clean "$PROJECT" -c Release -nologo -v q
fi

if [ -n "$VERSION_OVERRIDE" ]; then
  # Strip leading 'v' (e.g. v0.0.4 -> 0.0.4) for assembly metadata
  VER="${VERSION_OVERRIDE#v}"
  case "$VER" in
    ''|*[!0-9A-Za-z.+-]*)
      echo "Error: VERSION may contain only letters, digits, '.', '+', or '-'." >&2
      exit 1
      ;;
  esac
  VERSION_OVERRIDE="$VER"
  echo "Using version: $VER (from $VERSION_OVERRIDE)"
fi

# Release builds restore only from the checked-in graph. Opt-in trimming adds
# the SDK's linker dependencies, so evaluate that experimental graph in a
# temporary lock file and never rewrite the normal checked-in lock.
if [ "$TRIM" = true ]; then
  TRIM_LOCK_DIR=$(mktemp -d)
  cp "$REPO_ROOT/src/DnsmasqWebUI/packages.lock.json" "$TRIM_LOCK_DIR/packages.lock.json"
  echo "Trimming is experimental: restoring a separate temporary linker dependency graph."
  run_dotnet_with_version dotnet restore "$PROJECT" -p:SelfContained=true -p:PublishTrimmed=true \
    -p:NuGetLockFilePath="$TRIM_LOCK_DIR/packages.lock.json" --force-evaluate --use-lock-file
else
  run_dotnet_with_version dotnet restore "$PROJECT" -p:SelfContained=true --locked-mode
fi

if [ "$TRIM" = true ]; then
  echo "Publishing self-contained (trimmed, folder) for $RID..."
  run_dotnet_with_version dotnet publish "$PROJECT" \
    -c Release \
    -r "$RID" \
    --self-contained true \
    --no-restore \
    -p:PublishTrimmed=true \
    -p:NuGetLockFilePath="$TRIM_LOCK_DIR/packages.lock.json"
else
  echo "Publishing self-contained (no trim, folder) for $RID..."
  run_dotnet_with_version dotnet publish "$PROJECT" \
    -c Release \
    -r "$RID" \
    --self-contained true \
    --no-restore
fi

OUT_DIR="$REPO_ROOT/src/DnsmasqWebUI/bin/Release/net10.0/$RID/publish"
echo ""
# Advertise the side-effect-free runtime probe to the staged installer.
printf '%s\n' 'dnsmasq-webui --version v1' > "$OUT_DIR/installer-preflight"
normalize_publish_permissions "$OUT_DIR"
echo "Normalized generated payload permissions (directories 0755, files 0644, apphost/createdump 0755)."
echo "Done. Output: $OUT_DIR"
echo "Run on this host:    $OUT_DIR/DnsmasqWebUI"
echo "Copy to another:    rsync -av $OUT_DIR/ user@host:/opt/dnsmasq-webui/"
