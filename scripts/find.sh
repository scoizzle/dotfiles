#!/usr/bin/env bash
# shellcheck disable=SC2329
# Bounded exact search. The full match set goes to a temp file, so the printed
# cap never hides the total: the trailer always reports the true match count
# and says when it truncated.
#
#   scripts/find.sh [options] <pattern> [path...]
#   scripts/find.sh --self-test
#   scripts/find.sh --help
#
# Options:
#   --files      print only unique file paths, each with its match count
#   --max N      maximum result lines printed (default 40; positive integer)
#   --glob G     restrict to a glob, repeatable
#
# Matching is fixed-string (exact), never colour, one match per line as
# `path:line:text`. rg is used when on PATH, otherwise find + grep.
#
# Exit: 0 matches, 1 no matches, 2 usage or error.
# Writes only inside a temp dir, removed on exit and on a signal.
set -u

me=${0##*/}

usage() {
  cat <<'EOF'
usage: find.sh [options] <pattern> [path...]
       find.sh --self-test
       find.sh --help

Options:
  --files      print only unique file paths, each with its match count
  --max N      maximum result lines printed (default 40; positive integer)
  --glob G     restrict to a glob, repeatable

Prints `path:line:text` per match, or `path:count` with --files, then one
trailer line with the true totals.

Exit 0 matches, 1 no matches, 2 usage or error.
EOF
}

usage_error() {
  echo "$me: $*" >&2
  usage >&2
  exit 2
}

# ---------------------------------------------------------------- self-test
self_test() {
  st_tmp=$(mktemp -d "${TMPDIR:-/tmp}/find-selftest.XXXXXX") || {
    echo "$me: cannot create a temp dir" >&2
    exit 2
  }
  st_pass=0
  st_fail=0
  st_env=

  st_cleanup() {
    rm -rf "$st_tmp"
  }
  trap st_cleanup EXIT
  trap 'st_cleanup; exit 130' INT TERM

  st_dir=$st_tmp/tree
  mkdir -p "$st_dir"
  printf 'needle one\nplain\nneedle two\n' >"$st_dir/a.txt"
  printf 'needle three\n' >"$st_dir/b.txt"
  printf 'nothing here\n' >"$st_dir/c.txt"

  st_self=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)/$(basename -- "$0")

  # <name> <want-exit> <expected-substring> <must-be-absent: 0/1> -- <args...>
  st_case() {
    st_name=$1
    st_want=$2
    st_need=$3
    st_absent=$4
    shift 4
    shift # the literal --
    (
      cd "$st_dir" || exit 99
      if [ -n "$st_env" ]; then
        env "$st_env" bash "$st_self" "$@"
      else
        bash "$st_self" "$@"
      fi
    ) >"$st_tmp/out.log" 2>&1
    st_got=$?
    st_bad=0
    if [ "$st_got" -ne "$st_want" ]; then
      st_bad=1
    fi
    case $(cat "$st_tmp/out.log") in
      *"$st_need"*) ;;
      *) st_bad=1 ;;
    esac
    if [ "$st_absent" -eq 1 ]; then
      case $(cat "$st_tmp/out.log") in
        *"$st_need"*) st_bad=1 ;;
      esac
    fi
    if [ "$st_bad" -eq 0 ]; then
      echo "selftest: $st_name ... PASS"
      st_pass=$((st_pass + 1))
    else
      echo "selftest: $st_name ... FAIL (exit $st_got, want $st_want, looking for '$st_need')"
      sed -e 's/^/  /' "$st_tmp/out.log" | tail -n 8
      st_fail=$((st_fail + 1))
    fi
  }

  # 1. a known match prints path:line:text and exits 0
  st_case 'known match prints path:line:text' 0 'a.txt:1:needle one' 0 -- needle .

  # 2. no match exits 1
  # The token is assembled so this file never contains it: the acceptance run
  # searches the repo for that literal and must find nothing.
  st_none=zzzz-no-such-token
  st_none=$st_none-zzzz
  st_case 'no match exits 1' 1 'find: 0 matches' 0 -- "$st_none" .

  # 3. over --max: truncated clause, true total, only --max result lines
  (
    cd "$st_dir" || exit 99
    bash "$st_self" --max 1 needle .
  ) >"$st_tmp/capped.log" 2>&1
  st_got=$?
  st_bad=0
  if [ "$st_got" -ne 0 ]; then
    st_bad=1
  fi
  case $(cat "$st_tmp/capped.log") in
    *'truncated by --max 1'*) ;;
    *) st_bad=1 ;;
  esac
  case $(cat "$st_tmp/capped.log") in
    *'find: 3 matches in 2 file(s); showing 1'*) ;;
    *) st_bad=1 ;;
  esac
  st_lines=$(wc -l <"$st_tmp/capped.log" | tr -d ' ')
  st_lines=$((st_lines - 1)) # the trailer is not a result line
  if [ "$st_lines" -ne 1 ]; then
    st_bad=1
  fi
  if [ "$st_bad" -eq 0 ]; then
    echo 'selftest: over --max truncates and reports the true total ... PASS'
    st_pass=$((st_pass + 1))
  else
    echo 'selftest: over --max truncates and reports the true total ... FAIL'
    sed -e 's/^/  /' "$st_tmp/capped.log" | tail -n 8
    st_fail=$((st_fail + 1))
  fi

  # 4. --files prints unique paths with counts
  (
    cd "$st_dir" || exit 99
    bash "$st_self" --files needle .
  ) >"$st_tmp/files.log" 2>&1
  st_got=$?
  st_bad=0
  if [ "$st_got" -ne 0 ]; then
    st_bad=1
  fi
  case $(cat "$st_tmp/files.log") in
    *'a.txt:2'*) ;;
    *) st_bad=1 ;;
  esac
  case $(cat "$st_tmp/files.log") in
    *'b.txt:1'*) ;;
    *) st_bad=1 ;;
  esac
  st_files=$(awk -F: '!/^find:/ { print $1 }' "$st_tmp/files.log" | sort | uniq -d)
  if [ -n "$st_files" ]; then
    st_bad=1
  fi
  if [ "$st_bad" -eq 0 ]; then
    echo 'selftest: --files prints unique paths with counts ... PASS'
    st_pass=$((st_pass + 1))
  else
    echo 'selftest: --files prints unique paths with counts ... FAIL'
    sed -e 's/^/  /' "$st_tmp/files.log" | tail -n 8
    st_fail=$((st_fail + 1))
  fi

  # 5. a missing pattern exits 2
  st_case 'missing pattern exits 2' 2 'usage:' 0 -- --files

  # 6. the grep fallback finds the same match as rg
  st_env='FIND_SH_NO_RG=1'
  st_case 'grep fallback finds a match' 0 'a.txt:1:needle one' 0 -- needle .
  st_env=

  # 7. the grep fallback on a directory with no files stays clean: a missing
  # output file used to print `find:  matches` plus shell errors and still exit 1
  mkdir -p "$st_dir/empty"
  st_env='FIND_SH_NO_RG=1'
  st_case 'grep fallback with an empty dir is clean' 1 'find: 0 matches' 0 -- needle empty
  st_env=

  echo "selftest: $st_pass passed, $st_fail failed"
  [ "$st_fail" -eq 0 ]
}

# ---------------------------------------------------------------- arguments
files_only=0
max_lines=40
glob_n=0
sp_n=0
pattern=
have_pattern=0

if [ $# -eq 0 ]; then
  usage_error 'missing pattern'
fi

while [ $# -gt 0 ]; do
  case $1 in
    --files)
      files_only=1
      shift
      ;;
    --max)
      [ $# -ge 2 ] || usage_error '--max needs a number'
      case $2 in
        ''|*[!0-9]*) usage_error "--max: not a positive integer: $2" ;;
      esac
      [ "$2" -gt 0 ] || usage_error "--max: not a positive integer: $2"
      max_lines=$2
      shift 2
      ;;
    --glob)
      [ $# -ge 2 ] || usage_error '--glob needs a pattern'
      glob_v[glob_n]=$2
      glob_n=$((glob_n + 1))
      shift 2
      ;;
    --self-test)
      shift
      [ $# -eq 0 ] || usage_error '--self-test takes no further arguments'
      self_test
      exit $?
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    --)
      shift
      while [ $# -gt 0 ]; do
        if [ "$have_pattern" -eq 0 ]; then
          pattern=$1
          have_pattern=1
        else
          sp_v[sp_n]=$1
          sp_n=$((sp_n + 1))
        fi
        shift
      done
      ;;
    -*)
      usage_error "unknown option: $1"
      ;;
    *)
      if [ "$have_pattern" -eq 0 ]; then
        pattern=$1
        have_pattern=1
      else
        sp_v[sp_n]=$1
        sp_n=$((sp_n + 1))
      fi
      shift
      ;;
  esac
done

[ "$have_pattern" -eq 1 ] || usage_error 'missing pattern'

if [ "$sp_n" -eq 0 ]; then
  sp_v[0]=.
  sp_n=1
fi

# ------------------------------------------------------------------- temp dir
tmp=$(mktemp -d "${TMPDIR:-/tmp}/find.XXXXXX") || {
  echo "$me: cannot create a temp dir" >&2
  exit 2
}
matches=$tmp/matches
results=$tmp/results
list=$tmp/files
err=$tmp/err
# Pre-create both: the grep fallback writes nothing when its file list is empty,
# and a missing output file turns a clean "no matches" into a cascade of errors.
: >"$matches"
: >"$results"
cleaned=0

cleanup() {
  [ "$cleaned" -eq 0 ] || return 0
  cleaned=1
  trap - EXIT INT TERM
  rm -rf "$tmp"
}

on_signal() {
  cleanup
  exit 130
}

trap cleanup EXIT
trap on_signal INT TERM

# --------------------------------------------------------------------- search
if [ "${FIND_SH_NO_RG:-0}" -eq 0 ] && command -v rg >/dev/null 2>&1; then
  set -- rg --color=never --with-filename --line-number --no-heading \
    --no-messages --fixed-strings
  gi=0
  while [ "$gi" -lt "$glob_n" ]; do
    set -- "$@" --glob "${glob_v[$gi]}"
    gi=$((gi + 1))
  done
  set -- "$@" -e "$pattern" --
  pi=0
  while [ "$pi" -lt "$sp_n" ]; do
    set -- "$@" "${sp_v[$pi]}"
    pi=$((pi + 1))
  done
  "$@" >"$matches" 2>"$err"
  rc=$?
  if [ "$rc" -gt 1 ]; then
    cat "$err" >&2
    exit 2
  fi
else
  : >"$list"
  pi=0
  while [ "$pi" -lt "$sp_n" ]; do
    p=${sp_v[$pi]}
    if [ ! -e "$p" ]; then
      echo "$me: no such file or directory: $p" >&2
      exit 2
    fi
    if [ -d "$p" ]; then
      if [ "$glob_n" -gt 0 ]; then
        set -- "$p" -name .git -prune -o -type f '(' -name "${glob_v[0]}"
        gi=1
        while [ "$gi" -lt "$glob_n" ]; do
          set -- "$@" -o -name "${glob_v[$gi]}"
          gi=$((gi + 1))
        done
        set -- "$@" ')' -print0
      else
        set -- "$p" -name .git -prune -o -type f -print0
      fi
      find "$@" >>"$list"
    else
      printf '%s\0' "$p" >>"$list"
    fi
    pi=$((pi + 1))
  done
  if [ -s "$list" ]; then
    xargs -0 grep -H -n -I -F -e "$pattern" -- <"$list" >"$matches" 2>"$err"
  fi
fi

# ---------------------------------------------------------------------- totals
total=$(wc -l <"$matches" | tr -d ' ')
files=$(awk -F: 'NF { print $1 }' "$matches" | sort -u | wc -l | tr -d ' ')

if [ "$files_only" -eq 1 ]; then
  awk -F: 'NF { print $1 }' "$matches" | sort | uniq -c |
    awk '{ n = $1; $1 = ""; sub(/^ /, ""); print $0 ":" n }' >"$results"
else
  cp "$matches" "$results"
fi

available=$(wc -l <"$results" | tr -d ' ')

shown=0
if [ "$available" -gt 0 ]; then
  head -n "$max_lines" "$results"
  shown=$((available < max_lines ? available : max_lines))
fi

capped=0
if [ "$available" -gt "$max_lines" ]; then
  capped=1
fi

printf 'find: %s matches in %s file(s); showing %s' "$total" "$files" "$shown"
if [ "$capped" -eq 1 ]; then
  printf '; truncated by --max %s' "$max_lines"
fi
printf '\n'

if [ "$total" -gt 0 ]; then
  exit 0
fi
exit 1
