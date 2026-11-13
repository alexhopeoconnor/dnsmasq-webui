#!/usr/bin/env sh
# Focused regression for generated self-contained publish permissions.
#
# The mocked dotnet publish copies restrictive cache files (0700/0600) into a temporary
# publish directory. The real publisher must make the output usable without widening the
# cache, source, or private originals. No dotnet build and no Docker call is performed.
set -eu

SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
TEST_DIR=$(mktemp -d)
trap 'rm -rf "$TEST_DIR"' 0
trap 'exit 1' HUP INT TERM
TEST_SHELL_BIN=${TEST_SHELL_BIN:-${TEST_SHELL:-sh}}
TEST_SHELL_ARG=${TEST_SHELL_ARG:-}
run_test_shell() {
  if [ -n "$TEST_SHELL_ARG" ]; then "$TEST_SHELL_BIN" "$TEST_SHELL_ARG" "$@"; else "$TEST_SHELL_BIN" "$@"; fi
}

REPO="$TEST_DIR/repo"
PUBLISH_DIR="$REPO/src/DnsmasqWebUI/bin/Release/net10.0/linux-x64/publish"
CALLS="$TEST_DIR/dotnet-calls"
export CALLS
export MOCK_REPO_ROOT="$REPO"
export MOCK_TEST_DIR="$TEST_DIR"

mkdir -p "$TEST_DIR/bin" "$REPO/scripts" "$REPO/src/DnsmasqWebUI"
cp "$SCRIPT_DIR/publish-self-contained.sh" "$REPO/scripts/publish-self-contained.sh"
chmod 755 "$REPO/scripts/publish-self-contained.sh"
printf '<Project />\n' > "$REPO/src/DnsmasqWebUI/DnsmasqWebUI.csproj"
chmod 644 "$REPO/src/DnsmasqWebUI/DnsmasqWebUI.csproj"
mkdir -p "$REPO/src/DnsmasqWebUI/private"
chmod 700 "$REPO/src/DnsmasqWebUI/private"
printf 'source private setting\n' > "$REPO/src/DnsmasqWebUI/appsettings.Local.json"
chmod 600 "$REPO/src/DnsmasqWebUI/appsettings.Local.json"
printf 'source private file\n' > "$REPO/src/DnsmasqWebUI/private/source.txt"
chmod 600 "$REPO/src/DnsmasqWebUI/private/source.txt"
printf 'outside private file\n' > "$TEST_DIR/private-original"
chmod 600 "$TEST_DIR/private-original"

cat > "$TEST_DIR/bin/dotnet" <<'MOCK'
#!/bin/sh
printf '%s\n' "$*" >> "$CALLS"
case "$1" in
  clean|restore)
    exit 0
    ;;
  publish)
    rid=linux-x64
    while [ "$#" -gt 0 ]; do
      case "$1" in
        -r) shift; rid=${1:-} ;;
      esac
      shift
    done
    [ -n "$rid" ] || { echo 'mock publish lacks a RID' >&2; exit 97; }
    out="$MOCK_REPO_ROOT/src/DnsmasqWebUI/bin/Release/net10.0/$rid/publish"
    rm -rf "$out"
    mkdir -p "$out/wwwroot"
    chmod 700 "$out" "$out/wwwroot"
    cache="$MOCK_TEST_DIR/cache"
    rm -rf "$cache"
    mkdir -p "$cache"
    chmod 700 "$cache"
    create() { printf '%s\n' "$2" > "$1"; chmod "$3" "$1"; }
    create "$cache/DnsmasqWebUI" apphost 755
    create "$cache/libhostfxr.so" hostfxr 700
    create "$cache/libcoreclr.so" coreclr 700
    create "$cache/DnsmasqWebUI.dll" managed 700
    create "$cache/createdump" createdump 700
    create "$cache/app.css" css 700
    create "$cache/appsettings.Local.json" local 600
    cp -p "$cache/DnsmasqWebUI" "$out/DnsmasqWebUI"
    cp -p "$cache/libhostfxr.so" "$out/libhostfxr.so"
    cp -p "$cache/libcoreclr.so" "$out/libcoreclr.so"
    cp -p "$cache/DnsmasqWebUI.dll" "$out/DnsmasqWebUI.dll"
    cp -p "$cache/createdump" "$out/createdump"
    cp -p "$cache/app.css" "$out/wwwroot/app.css"
    cp -p "$cache/appsettings.Local.json" "$out/appsettings.Local.json"
    case "${PUBLISH_SCENARIO:-normal}" in
      hardlink)
        rm -f "$out/libhostfxr.so"
        ln "$cache/libhostfxr.so" "$out/libhostfxr.so"
        ;;
      symlink)
        rm -f "$out/libhostfxr.so"
        ln -s "$cache/libhostfxr.so" "$out/libhostfxr.so"
        ;;
    esac
    ;;
  *)
    echo "unexpected mock dotnet command: $1" >&2
    exit 97
    ;;
esac
MOCK
chmod +x "$TEST_DIR/bin/dotnet"
PATH="$TEST_DIR/bin:$PATH"
export PATH

mode_of() {
  stat -c '%a' "$1"
}

assert_mode() {
  actual=$(mode_of "$1")
  [ "$actual" = "$2" ] || {
    cat "$TEST_DIR/publish.log" >&2 2>/dev/null || true
    echo "FAIL: $1 has mode $actual, expected $2" >&2
    exit 1
  }
}

run_publish() {
  if run_test_shell "$REPO/scripts/publish-self-contained.sh" linux-x64 > "$TEST_DIR/publish.log" 2>&1; then
    PUBLISH_RC=0
  else
    PUBLISH_RC=$?
  fi
}

PUBLISH_SCENARIO=normal
export PUBLISH_SCENARIO
run_publish
[ "$PUBLISH_RC" -eq 0 ] || { cat "$TEST_DIR/publish.log" >&2; exit 1; }
assert_mode "$PUBLISH_DIR" 755
assert_mode "$PUBLISH_DIR/wwwroot" 755
assert_mode "$PUBLISH_DIR/DnsmasqWebUI" 755
assert_mode "$PUBLISH_DIR/createdump" 755
assert_mode "$PUBLISH_DIR/libhostfxr.so" 644
assert_mode "$PUBLISH_DIR/libcoreclr.so" 644
assert_mode "$PUBLISH_DIR/DnsmasqWebUI.dll" 644
assert_mode "$PUBLISH_DIR/wwwroot/app.css" 644
assert_mode "$PUBLISH_DIR/installer-preflight" 644
# Private local settings in output are never widened; they are a verify-publish failure.
assert_mode "$PUBLISH_DIR/appsettings.Local.json" 600
[ "$(cat "$PUBLISH_DIR/installer-preflight")" = 'dnsmasq-webui --version v1' ]
# Source, private originals and the cache used by the copy remain untouched.
assert_mode "$REPO/src/DnsmasqWebUI/appsettings.Local.json" 600
assert_mode "$REPO/src/DnsmasqWebUI/private" 700
assert_mode "$REPO/src/DnsmasqWebUI/private/source.txt" 600
assert_mode "$TEST_DIR/private-original" 600
assert_mode "$TEST_DIR/cache" 700
assert_mode "$TEST_DIR/cache/libhostfxr.so" 700
assert_mode "$TEST_DIR/cache/appsettings.Local.json" 600

PUBLISH_SCENARIO=hardlink
export PUBLISH_SCENARIO
run_publish
[ "$PUBLISH_RC" -ne 0 ] || { echo 'hard-linked payload was accepted' >&2; exit 1; }
grep -Fq 'hard-linked files' "$TEST_DIR/publish.log"
assert_mode "$TEST_DIR/cache/libhostfxr.so" 700
assert_mode "$REPO/src/DnsmasqWebUI/appsettings.Local.json" 600
assert_mode "$TEST_DIR/private-original" 600

PUBLISH_SCENARIO=symlink
export PUBLISH_SCENARIO
run_publish
[ "$PUBLISH_RC" -ne 0 ] || { echo 'symlinked payload was accepted' >&2; exit 1; }
grep -Fq 'symbolic links' "$TEST_DIR/publish.log"
[ -L "$PUBLISH_DIR/libhostfxr.so" ]
assert_mode "$TEST_DIR/cache/libhostfxr.so" 700
assert_mode "$REPO/src/DnsmasqWebUI/appsettings.Local.json" 600
assert_mode "$TEST_DIR/private-original" 600

printf 'generated payload permission checks passed\n'
