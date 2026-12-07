#!/usr/bin/env bash
# Check that every LESSONS.md row names a real enforcer in its third cell:
# a path to a file in this repo, `per repo:` plus a reason, or `trust:` plus
# a reason. A `trust:` row passes: it records what nothing enforces.
#
#   scripts/check-lessons.sh            check LESSONS.md
#   scripts/check-lessons.sh --fixtures run the positive and negative cases
#
# Exit 0 when nothing is malformed, 1 otherwise, 2 on usage error.
set -u

me=${0##*/}
self=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)/$(basename -- "$0")
root=${CHECK_LESSONS_ROOT:-$(CDPATH='' cd -- "$(dirname -- "$0")/.." && pwd)}
file=${CHECK_LESSONS_FILE:-$root/LESSONS.md}

usage() {
  cat <<'EOF'
usage: check-lessons.sh [--fixtures]
EOF
}

trim() {
  printf '%s' "$1" | sed -e 's/^[[:space:]]*//' -e 's/[[:space:]]*$//'
}

# classify <cell>: prints ok=path|per-repo|trust or bad
classify() {
  cell=$1
  # backticks are prose, not part of the enforcer
  cell=${cell//\`/}
  cell=$(trim "$cell")
  if [ -z "$cell" ]; then
    echo bad
    return
  fi
  case $cell in
    'trust:'*)
      rest=$(trim "${cell#trust:}")
      if [ "${#rest}" -ge 10 ]; then echo trust; else echo bad; fi
      return
      ;;
    'per repo:'*)
      rest=$(trim "${cell#per repo:}")
      if [ "${#rest}" -ge 10 ]; then echo per-repo; else echo bad; fi
      return
      ;;
  esac
  tok=${cell%%[[:space:]]*}
  if [ -n "$tok" ] && [ -e "$root/$tok" ]; then
    echo path
    return
  fi
  echo bad
}

# check <lessons file>: prints the summary, row problems on stderr; exit 0/1
check() {
  check_file=$1
  if [ ! -f "$check_file" ]; then
    echo "$me: no such file: $check_file" >&2
    exit 2
  fi
  rows=0
  enforced=0
  trust=0
  bad=0
  header=0
  lineno=0
  while IFS= read -r line || [ -n "$line" ]; do
    lineno=$((lineno + 1))
    case $line in
      '|'*|' |'*) ;;
      *) continue ;;
    esac
    body=${line#"${line%%|*}"}
    body=${body#|}
    body=${body%|}
    if [ "$header" -eq 0 ]; then
      header=1
      continue
    fi
    IFS='|' read -r -a cells <<<"$body"
    first=$(trim "${cells[0]:-}")
    case $first in
      ---*|:---*) continue ;; # separator row
    esac
    cell=${cells[2]:-}
    kind=$(classify "$cell")
    rows=$((rows + 1))
    case $kind in
      path|per-repo) enforced=$((enforced + 1)) ;;
      trust) trust=$((trust + 1)) ;;
      *)
        bad=$((bad + 1))
        echo "$check_file:$lineno: bad enforcer: $(trim "$cell")" >&2
        ;;
    esac
  done <"$check_file"

  echo "lessons: $rows rows, $enforced enforced, $trust trust"
  if [ "$bad" -gt 0 ]; then
    return 1
  fi
  return 0
}

fixtures() {
  ft=$(mktemp -d "${TMPDIR:-/tmp}/check-lessons-fixtures.XXXXXX") || {
    echo "$me: cannot create a temp dir" >&2
    exit 2
  }
  trap 'rm -rf "$ft"' EXIT
  trap 'rm -rf "$ft"; exit 130' INT TERM

  mkdir -p "$ft/root/scripts"
  : >"$ft/root/scripts/verify.sh"
  : >"$ft/root/AGENTS.md"

  fhead='| Rule | Why (evidence) | Enforced by |
| --- | --- | --- |'

  f_pass=$ft/pass.md
  {
    echo "$fhead"
    echo '| A rule | why it exists | scripts/verify.sh |'
    echo '| B rule | why it exists | trust: nothing counts this yet, checked by eye |'
    echo '| C rule | why it exists | per repo: CA1510 at warning in .editorconfig |'
  } >"$f_pass"

  f_empty=$ft/empty.md
  {
    echo "$fhead"
    echo '| A rule | why it exists |   |'
  } >"$f_empty"

  f_trust=$ft/trust.md
  {
    echo "$fhead"
    echo '| A rule | why it exists | trust: |'
  } >"$f_trust"

  f_missing=$ft/missing.md
  {
    echo "$fhead"
    echo '| A rule | why it exists | scripts/nope.sh |'
  } >"$f_missing"

  f_none=$ft/none.md
  {
    echo "$fhead"
    echo '| A rule | why it exists | none yet |'
  } >"$f_none"

  f_count=0
  f_ok=0
  f_bad=0

  f_case() { # <name> <want-exit> <file>
    f_name=$1
    f_want=$2
    f_file=$3
    CHECK_LESSONS_ROOT=$ft/root CHECK_LESSONS_FILE=$f_file bash "$self" \
      >"$ft/out.log" 2>&1
    f_got=$?
    f_count=$((f_count + 1))
    if [ "$f_got" -eq "$f_want" ]; then
      echo "fixtures: $f_name ... PASS"
      f_ok=$((f_ok + 1))
    else
      echo "fixtures: $f_name ... FAIL (exit $f_got, want $f_want)"
      sed -e 's/^/  /' "$ft/out.log" | tail -n 8
      f_bad=$((f_bad + 1))
    fi
  }

  f_case 'valid table passes' 0 "$f_pass"
  f_case 'empty enforcer cell fails' 1 "$f_empty"
  f_case 'trust: with no reason fails' 1 "$f_trust"
  f_case 'path to a nonexistent repo file fails' 1 "$f_missing"
  f_case 'none yet fails' 1 "$f_none"

  echo "fixtures: $f_ok passed, $f_bad failed"
  [ "$f_bad" -eq 0 ]
}

case ${1:-} in
  '') check "$file" ;;
  --fixtures)
    [ $# -eq 1 ] || {
      usage >&2
      exit 2
    }
    fixtures
    ;;
  -h|--help)
    usage
    exit 0
    ;;
  *)
    usage >&2
    exit 2
    ;;
esac
