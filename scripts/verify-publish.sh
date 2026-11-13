#!/usr/bin/env sh
# Inspect release contents and execute only the side-effect-free version command.
# Run on a Docker host whose native architecture matches the requested RID.
set -eu
SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
[ "$#" -ge 2 ] || { echo "Usage: $0 RID PUBLISH_DIR [VERSION]" >&2; exit 1; }
rid=$1
publish_dir=$(CDPATH= cd -- "$2" && pwd)
expected_version=${3:-}
case "$rid" in
  linux-x64) platform=linux/amd64; runtime_image=mcr.microsoft.com/dotnet/runtime-deps:10.0.15 ;;
  linux-arm64) platform=linux/arm64; runtime_image=mcr.microsoft.com/dotnet/runtime-deps:10.0.15 ;;
  linux-musl-x64) platform=linux/amd64; runtime_image=mcr.microsoft.com/dotnet/runtime-deps:10.0.15-alpine3.24-extra ;;
  linux-musl-arm64) platform=linux/arm64; runtime_image=mcr.microsoft.com/dotnet/runtime-deps:10.0.15-alpine3.24-extra ;;
  *) echo "Unsupported release RID: $rid" >&2; exit 1 ;;
esac
native_arch=$(docker info --format '{{.Architecture}}')
case "$native_arch:$platform" in
  x86_64:linux/amd64|amd64:linux/amd64|aarch64:linux/arm64|arm64:linux/arm64) ;;
  *) echo "Runtime verification requires a native $platform Docker host (found $native_arch)." >&2; exit 1 ;;
esac
for file in DnsmasqWebUI DnsmasqWebUI.dll DnsmasqWebUI.runtimeconfig.json libcoreclr.so System.Private.CoreLib.dll installer-preflight wwwroot/app.css; do
  [ -s "$publish_dir/$file" ] || { echo "Missing release file: $file" >&2; exit 1; }
done
[ "$(cat "$publish_dir/installer-preflight")" = 'dnsmasq-webui --version v1' ]
runtime_version=$(sed -n 's/.*<RuntimeFrameworkVersion>\([^<]*\)<\/RuntimeFrameworkVersion>.*/\1/p' "$SCRIPT_DIR/../Directory.Build.props")
[ -n "$runtime_version" ] || { echo 'Pinned runtime version is missing.' >&2; exit 1; }
jq -e --arg expected "$runtime_version" '
  .runtimeOptions.includedFrameworks as $frameworks |
  any($frameworks[]; .name == "Microsoft.NETCore.App" and .version == $expected) and
  any($frameworks[]; .name == "Microsoft.AspNetCore.App" and .version == $expected)
' "$publish_dir/DnsmasqWebUI.runtimeconfig.json" >/dev/null || {
  echo "Packaged runtime does not match pinned version $runtime_version." >&2; exit 1;
}
if find "$publish_dir" -type f \( -name 'appsettings.Local.json' -o -name 'appsettings.local.json' -o -name 'appsettings.Overrides.json' -o -name 'appsettings.*.local.json' -o -name '.env' -o -name '.env.*' \) -print | grep -q .; then
  echo "Local configuration leaked into release payload." >&2
  exit 1
fi
# The installed payload is root-owned but executed by a custom service account. Verify the
# mode contract without relying on the current user's (possibly root) access. Symbolic links
# and hard links are rejected because their target/shared inode could bypass output-only modes.
symlinks=$(find "$publish_dir" -type l -print)
if [ -n "$symlinks" ]; then
  echo "Release payload contains symbolic links; refusing a non-private artifact:" >&2
  printf '%s\n' "$symlinks" >&2
  exit 1
fi
hard_links=$(find "$publish_dir" -type f -links +1 -print)
if [ -n "$hard_links" ]; then
  echo "Release payload contains hard-linked files; refusing shared inode metadata:" >&2
  printf '%s\n' "$hard_links" >&2
  exit 1
fi
unreadable_files=$(find "$publish_dir" -type f ! -perm -0044 -print)
if [ -n "$unreadable_files" ]; then
  echo "Release payload contains files that a non-root service account cannot read:" >&2
  printf '%s\n' "$unreadable_files" >&2
  exit 1
fi
untraversable_dirs=$(find "$publish_dir" -type d ! -perm -0055 -print)
if [ -n "$untraversable_dirs" ]; then
  echo "Release payload contains directories that a non-root service account cannot traverse:" >&2
  printf '%s\n' "$untraversable_dirs" >&2
  exit 1
fi
apphost_permissions=$(find "$publish_dir" -maxdepth 1 -type f -name DnsmasqWebUI ! -perm -0055 -print)
if [ -n "$apphost_permissions" ]; then
  echo "Release apphost is not readable/executable by a non-root service account:" >&2
  printf '%s\n' "$apphost_permissions" >&2
  exit 1
fi
# Use runtime-deps only (no installed dotnet host); Alpine's extra variant also
# supplies ICU so the probe uses the normal globalization configuration.
probe_name="dnsmasq-webui-runtime-probe-$$"
cleanup_probe() { docker rm -f "$probe_name" >/dev/null 2>&1 || true; }
trap cleanup_probe EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
# Run the probe as an unprivileged numeric user. Docker defaults to root, which would mask
# owner-only payload or directory modes that the real service account cannot use.
output=$(timeout 60 docker run --rm --name "$probe_name" --platform "$platform" --network none --read-only \
  --user 65534:65534 \
  -v "$publish_dir:/app:ro" -w /app "$runtime_image" /app/DnsmasqWebUI --version)
printf '%s: %s\n' "$rid" "$output"
if [ -n "$expected_version" ]; then
  expected_version=${expected_version#v}
  case "$output" in
    "dnsmasq-webui $expected_version"|"dnsmasq-webui $expected_version+"*) ;;
    *) echo "Release version does not match requested tag." >&2; exit 1 ;;
  esac
fi
