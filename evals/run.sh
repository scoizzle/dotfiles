#!/bin/sh
# Run eval cases against this checkout's AGENTS.md, opencode.json and tools.
#   evals/run.sh [-n RUNS] [-m MODEL] [CASE ...]   (default: every case, 3 runs, haiku)
# Prints one line per run and a score per case. Run dirs stay in $EVAL_OUT
# (default: a new temp dir) so a failure can be read afterwards.
set -eu
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/.." && pwd)
runs=3 model=haiku
while getopts n:m: o; do
  case $o in n) runs=$OPTARG ;; m) model=$OPTARG ;; *) exit 64 ;; esac
done
shift $((OPTIND - 1))
if [ $# -eq 0 ]; then
  for c in "$here"/cases/*/; do set -- "$@" "$(basename "$c")"; done
fi
out=${EVAL_OUT:-$(mktemp -d "${TMPDIR:-/tmp}/evals.XXXXXX")}
echo "run dirs: $out"
total_fail=0
for case in "$@"; do
  dir="$here/cases/$case"
  [ -d "$dir" ] || { echo "no such case: $case" >&2; exit 64; }
  pass=0 skip=0 n=0
  while [ "$n" -lt "$runs" ]; do
    n=$((n + 1))
    run="$out/$case.$n"; rm -rf "$run"; mkdir -p "$run"
    export EVAL_REPO="$repo" EVAL_RUN="$run"
    (cd "$run" && [ ! -x "$dir/setup.sh" ] || "$dir/setup.sh") > "$run/setup.log" 2>&1
    start=$(date +%s)
    if [ -f "$dir/prompt.md" ]; then
      wd="$run"; [ -d "$run/work" ] && wd="$run/work"
      mcp=""; [ -f "$run/mcp.json" ] && mcp="--mcp-config $run/mcp.json"
      # The agent sees this checkout's AGENTS.md, not the operator's
      # ~/.claude/CLAUDE.md or user settings, and only the case's MCP servers.
      (cd "$wd" && PATH="$run/bin:$PATH" timeout "${EVAL_TIMEOUT:-420}" claude -p \
        --model "$model" --setting-sources project --strict-mcp-config $mcp --no-session-persistence \
        --permission-mode bypassPermissions \
        --append-system-prompt-file "$repo/AGENTS.md" \
        --output-format stream-json --verbose < "$dir/prompt.md" \
        > "$run/transcript.jsonl" 2> "$run/claude.err") || echo "claude exit $?" >> "$run/claude.err"
    fi
    echo $(( $(date +%s) - start )) > "$run/seconds"
    rc=0; (cd "$run" && "$dir/check.sh") > "$run/check.log" 2>&1 || rc=$?
    case $rc in
      0) pass=$((pass + 1)); verdict=PASS ;;
      77) skip=$((skip + 1)); verdict=SKIP ;;
      *) verdict=FAIL ;;
    esac
    echo "$case #$n $verdict ($(cat "$run/seconds")s) $(tail -n 1 "$run/check.log")"
  done
  scored=$((runs - skip))
  echo "== $case: $pass/$scored pass ($model)"
  [ "$pass" -eq "$scored" ] || total_fail=1
done
exit $total_fail
