#!/usr/bin/env sh
# Inspect release contents and execute only the side-effect-free version command.
# Run on a Docker host with binfmt/QEMU registered for non-native architectures.
set -eu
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
for file in DnsmasqWebUI DnsmasqWebUI.dll DnsmasqWebUI.runtimeconfig.json libcoreclr.so System.Private.CoreLib.dll installer-preflight wwwroot/app.css; do
  [ -s "$publish_dir/$file" ] || { echo "Missing release file: $file" >&2; exit 1; }
done
[ "$(cat "$publish_dir/installer-preflight")" = 'dnsmasq-webui --version v1' ]
if find "$publish_dir" -type f \( -name 'appsettings.Local.json' -o -name 'appsettings.local.json' -o -name 'appsettings.Overrides.json' -o -name 'appsettings.*.local.json' -o -name '.env' -o -name '.env.*' \) -print | grep -q .; then
  echo "Local configuration leaked into release payload." >&2
  exit 1
fi
# Use runtime-deps only (no installed dotnet host); Alpine's extra variant also
# supplies ICU so the probe uses the normal globalization configuration.
output=$(docker run --rm --platform "$platform" --network none --read-only \
  -v "$publish_dir:/app:ro" -w /app "$runtime_image" /app/DnsmasqWebUI --version)
printf '%s: %s\n' "$rid" "$output"
if [ -n "$expected_version" ]; then
  expected_version=${expected_version#v}
  case "$output" in
    "dnsmasq-webui $expected_version"|"dnsmasq-webui $expected_version+"*) ;;
    *) echo "Release version does not match requested tag." >&2; exit 1 ;;
  esac
fi
