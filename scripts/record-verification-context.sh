#!/usr/bin/env sh
# Record reproducible provenance around one verification command.
#
# Usage:
#   record-verification-context.sh --artifacts DIR --check NAME [OPTIONS] [--] COMMAND [ARG...]
#
# The command inherits this process's stdio and environment. Its exit status is always
# returned unchanged, including on failure. Evidence goes to a unique directory beneath
# --artifacts (normally an ignored artifacts/ tree) and contains the source commit/tree,
# before/after cleanliness, tool versions, the redacted argv, start/finish times, declared
# output paths, and the command exit status.
#
# No environment dump is written. Redaction is intentionally limited: values following
# recognized credential-like option names and NAME=value assignments are replaced with
# [REDACTED]. URLs, positional arguments and arbitrary text are recorded verbatim, so do
# not route credential-bearing commands through this helper.
#
# A dirty source tree is recorded as dirty-source-tree; a failed source query is recorded
# as unavailable. Neither is labelled as a clean or verified-source result. The wrapper
# refuses to nest because nested wrappers make the recorded command identity ambiguous.
set -u

usage() {
  cat <<'EOF'
Usage: scripts/record-verification-context.sh --artifacts DIR --check NAME [OPTIONS] [--] COMMAND [ARG...]

Options:
  --artifacts DIR    Ignored artifact root; a unique check directory is created beneath it.
  --check NAME       Short check identity (letters, digits, dot, underscore, dash).
  --label TEXT       Optional human-readable label.
  --source-root DIR  Git checkout to describe (default: repository containing the cwd).
  --output PATH      Repeatable path produced by the command; recorded in outputs.txt.
  -h, --help         Show this help.

The command exit status is preserved. Nested invocation is refused.

Redaction is limited to recognized credential-like option names and NAME=value
assignments. URLs, positional arguments and arbitrary text are recorded verbatim; do not
run credential-bearing commands through this helper.
EOF
}

fail() {
  printf '%s\n' "record-verification-context: $*" >&2
  exit 2
}

shell_quote() {
  printf "'%s'" "$(printf '%s' "$1" | sed "s/'/'\"'\"'/g")"
}

is_sensitive_name() {
  # Keep flag names visible while hiding values that commonly carry credentials.
  printf '%s\n' "$1" | grep -Eiq '(^|[^a-z])(token|secret|password|passwd|credential|api[_-]?key|private[_-]?key|authorization|auth)($|[^a-z])'
}

resolve_path() {
  case "$1" in
    /*) printf '%s\n' "$1" ;;
    *) printf '%s\n' "$PWD/$1" ;;
  esac
}

write_source_snapshot() {
  destination=$1
  if [ -n "$SOURCE_ROOT" ]; then
    repo=$SOURCE_ROOT
  else
    repo=$(git -C "$PWD" rev-parse --show-toplevel 2>/dev/null) || repo=''
  fi

  if [ -z "$repo" ]; then
    {
      printf '%s\n' 'repository: unavailable'
      printf '%s\n' 'commit: unavailable'
      printf '%s\n' 'tree: unavailable'
      printf '%s\n' 'clean: unknown'
      printf '%s\n' 'reason: not inside a git repository'
      printf '%s\n' 'status:'
    } > "$destination"
    return
  fi

  source_query=ok
  if commit=$(git -C "$repo" rev-parse HEAD 2>/dev/null); then
    commit_query=ok
  else
    commit='unavailable'
    commit_query=failed
    source_query=failed
  fi
  if tree=$(git -C "$repo" rev-parse 'HEAD^{tree}' 2>/dev/null); then
    tree_query=ok
  else
    tree='unavailable'
    tree_query=failed
    source_query=failed
  fi
  if status=$(git -C "$repo" status --porcelain=v1 --untracked-files=normal 2>/dev/null); then
    status_query=ok
  else
    status=''
    status_query=failed
    source_query=failed
  fi

  {
    printf 'repository: %s\n' "$repo"
    printf 'commit: %s\n' "$commit"
    printf 'tree: %s\n' "$tree"
    if [ "$source_query" = failed ]; then
      printf '%s\n' 'clean: unknown'
      printf 'reason: source query failed (commit=%s tree=%s status=%s)\n' \
        "$commit_query" "$tree_query" "$status_query"
    elif [ -n "$status" ]; then
      printf '%s\n' 'clean: no'
      printf 'reason: working tree has local changes\n'
    else
      printf '%s\n' 'clean: yes'
      printf 'reason: working tree matches HEAD\n'
    fi
    printf 'commit-query: %s\n' "$commit_query"
    printf 'tree-query: %s\n' "$tree_query"
    printf 'status-query: %s\n' "$status_query"
    printf '%s\n' 'status:'
    printf '%s\n' "$status"
  } > "$destination"
}

clean_state() {
  snapshot=$1
  if grep -q '^clean: yes$' "$snapshot" 2>/dev/null; then
    printf '%s\n' 'yes'
  elif grep -q '^clean: no$' "$snapshot" 2>/dev/null; then
    printf '%s\n' 'no'
  else
    printf '%s\n' 'unknown'
  fi
}

record_tool() {
  tool_name=$1
  shift
  tool_path=$(command -v "$tool_name" 2>/dev/null || true)
  if [ -z "$tool_path" ]; then
    printf '%s: unavailable\n' "$tool_name"
    return
  fi
  tool_version=$("$@" 2>&1 | sed -n '1p')
  [ -n "$tool_version" ] || tool_version='(no version output)'
  printf '%s: %s [%s]\n' "$tool_name" "$tool_version" "$tool_path"
}

write_tools() {
  destination=$1
  {
    printf 'recorded-at: %s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)"
    printf 'kernel: %s\n' "$(uname -srm 2>/dev/null || printf '%s\n' unavailable)"
    printf 'sh: %s\n' "$(command -v sh 2>/dev/null || printf '%s\n' unavailable)"
    record_tool git git --version
    record_tool dotnet dotnet --version
    record_tool docker docker --version
    record_tool curl curl --version
    record_tool jq jq --version
    record_tool node node --version
    record_tool npm npm --version
    record_tool actionlint actionlint --version
    record_tool bash bash --version
    record_tool busybox busybox
  } > "$destination"
}

write_ci_context() {
  destination=$1
  {
    for name in GITHUB_ACTIONS GITHUB_EVENT_NAME GITHUB_REF GITHUB_REF_TYPE GITHUB_SHA \
      GITHUB_RUN_ID GITHUB_RUN_ATTEMPT GITHUB_WORKFLOW GITHUB_JOB RUNNER_OS RUNNER_ARCH; do
      value=$(printenv "$name" 2>/dev/null || true)
      [ -z "$value" ] || printf '%s: %s\n' "$name" "$value"
    done
  } > "$destination"
}

write_command_record() {
  : > "$RUN_DIR/command.argv"
  command_display=''
  redact_next=0

  for argument do
    recorded=$argument
    if [ "$redact_next" -eq 1 ]; then
      recorded='[REDACTED]'
      redact_next=0
    else
      case "$recorded" in
        --*=*)
          option_name=${recorded%%=*}
          if is_sensitive_name "$option_name"; then
            recorded="$option_name=[REDACTED]"
          fi
          ;;
        [A-Za-z_][A-Za-z0-9_]*=*)
          option_name=${recorded%%=*}
          if is_sensitive_name "$option_name"; then
            recorded="$option_name=[REDACTED]"
          fi
          ;;
      esac

      case "$argument" in
        -*=*) : ;;
        -*)
          if is_sensitive_name "$argument"; then
            redact_next=1
          fi
          ;;
      esac
    fi

    quoted=$(shell_quote "$recorded")
    printf '%s\n' "$quoted" >> "$RUN_DIR/command.argv"
    if [ -z "$command_display" ]; then
      command_display=$quoted
    else
      command_display="$command_display $quoted"
    fi
  done

  printf '%s\n' "$command_display" > "$RUN_DIR/command.txt"
}

ARTIFACT_ROOT=''
CHECK_NAME=''
LABEL=''
SOURCE_ROOT=''
OUTPUTS=''

while [ $# -gt 0 ]; do
  case "$1" in
    --artifacts)
      shift
      [ $# -gt 0 ] || fail '--artifacts requires a value'
      ARTIFACT_ROOT=$1
      shift
      ;;
    --check)
      shift
      [ $# -gt 0 ] || fail '--check requires a value'
      CHECK_NAME=$1
      shift
      ;;
    --label)
      shift
      [ $# -gt 0 ] || fail '--label requires a value'
      LABEL=$1
      shift
      ;;
    --source-root)
      shift
      [ $# -gt 0 ] || fail '--source-root requires a value'
      SOURCE_ROOT=$1
      shift
      ;;
    --output)
      shift
      [ $# -gt 0 ] || fail '--output requires a value'
      OUTPUTS="${OUTPUTS}${1}
"
      shift
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    --)
      shift
      break
      ;;
    -*)
      fail "unknown option: $1"
      ;;
    *)
      break
      ;;
  esac
done

[ $# -gt 0 ] || fail 'a command is required after the options'
[ -n "$ARTIFACT_ROOT" ] || fail '--artifacts is required'
[ -n "$CHECK_NAME" ] || fail '--check is required'
case "$CHECK_NAME" in
  *[!A-Za-z0-9._-]*) fail "invalid --check value: $CHECK_NAME" ;;
esac

if [ -n "${DNSMASQ_WEBUI_VERIFICATION_CONTEXT_DIR:-}" ]; then
  fail "nested verification wrapper refused (already recording $DNSMASQ_WEBUI_VERIFICATION_CONTEXT_DIR)"
fi

if [ -n "$SOURCE_ROOT" ]; then
  source_root_input=$(resolve_path "$SOURCE_ROOT")
  SOURCE_ROOT=$(git -C "$source_root_input" rev-parse --show-toplevel 2>/dev/null) || \
    fail "--source-root is not inside a git repository: $source_root_input"
fi

ARTIFACT_ROOT=$(resolve_path "$ARTIFACT_ROOT")
mkdir -p "$ARTIFACT_ROOT" || fail "cannot create artifact root: $ARTIFACT_ROOT"

stamp=$(date -u +%Y%m%dT%H%M%SZ)
RUN_DIR="$ARTIFACT_ROOT/$CHECK_NAME.$stamp.$$"
suffix=0
while ! mkdir "$RUN_DIR" 2>/dev/null; do
  suffix=$((suffix + 1))
  [ "$suffix" -lt 100 ] || fail "cannot create a unique evidence directory beneath $ARTIFACT_ROOT"
  RUN_DIR="$ARTIFACT_ROOT/$CHECK_NAME.$stamp.$$.$suffix"
done

START_EPOCH=$(date -u +%s)
START_TIME=$(date -u +%Y-%m-%dT%H:%M:%SZ)
printf '%s\n' "$START_TIME" > "$RUN_DIR/start.txt"

write_source_snapshot "$RUN_DIR/source-before.txt"
write_tools "$RUN_DIR/tools.txt"
write_ci_context "$RUN_DIR/ci.txt"
write_command_record "$@"

# The child command receives this marker so an accidental second wrapper fails instead of
# producing a nested, ambiguous provenance chain.
DNSMASQ_WEBUI_VERIFICATION_CONTEXT_DIR=$RUN_DIR
export DNSMASQ_WEBUI_VERIFICATION_CONTEXT_DIR

"$@"
STATUS=$?

FINISH_EPOCH=$(date -u +%s)
FINISH_TIME=$(date -u +%Y-%m-%dT%H:%M:%SZ)
DURATION=$((FINISH_EPOCH - START_EPOCH))
printf '%s\n' "$FINISH_TIME" > "$RUN_DIR/finish.txt"
printf '%s\n' "$STATUS" > "$RUN_DIR/exit-status.txt"

write_source_snapshot "$RUN_DIR/source-after.txt"

: > "$RUN_DIR/outputs.txt"
if [ -n "$OUTPUTS" ]; then
  printf '%s' "$OUTPUTS" | while IFS= read -r output_path; do
    [ -n "$output_path" ] || continue
    resolve_path "$output_path" >> "$RUN_DIR/outputs.txt"
  done
fi

CLEAN_BEFORE=$(clean_state "$RUN_DIR/source-before.txt")
CLEAN_AFTER=$(clean_state "$RUN_DIR/source-after.txt")
if [ "$CLEAN_BEFORE" = yes ] && [ "$CLEAN_AFTER" = yes ]; then
  PROVENANCE='clean-source'
elif [ "$CLEAN_BEFORE" = no ] || [ "$CLEAN_AFTER" = no ]; then
  PROVENANCE='dirty-source-tree (not a clean-source verification)'
else
  PROVENANCE='unavailable (source state could not be verified)'
fi

{
  printf 'check: %s\n' "$CHECK_NAME"
  [ -z "$LABEL" ] || printf 'label: %s\n' "$LABEL"
  printf 'start: %s\n' "$START_TIME"
  printf 'finish: %s\n' "$FINISH_TIME"
  printf 'duration-seconds: %s\n' "$DURATION"
  printf 'cwd: %s\n' "$PWD"
  printf 'command: %s\n' "$(cat "$RUN_DIR/command.txt")"
  printf 'exit-status: %s\n' "$STATUS"
  printf 'artifacts: %s\n' "$RUN_DIR"
  printf 'source-clean-before: %s\n' "$CLEAN_BEFORE"
  printf 'source-clean-after: %s\n' "$CLEAN_AFTER"
  printf 'source-provenance: %s\n' "$PROVENANCE"
  printf '%s\n' 'redaction: limited to recognized credential-like option names and NAME=value assignments; URLs/positional text are not scanned; environment not dumped; do not record credential-bearing commands'
  printf '%s\n' 'outputs:'
  cat "$RUN_DIR/outputs.txt"
} > "$RUN_DIR/context.txt"
printf '%s\n' "$PROVENANCE" > "$RUN_DIR/provenance.txt"

if [ "$PROVENANCE" = 'dirty-source-tree (not a clean-source verification)' ]; then
  printf '%s\n' "record-verification-context: source tree was not clean; marked dirty-source-tree ($RUN_DIR)" >&2
elif [ "$PROVENANCE" = 'unavailable (source state could not be verified)' ]; then
  printf '%s\n' "record-verification-context: source state unavailable; evidence is not a clean-source verification ($RUN_DIR)" >&2
fi

exit "$STATUS"
