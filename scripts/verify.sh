#!/usr/bin/env bash
# shellcheck disable=SC2329
# Mechanical acceptance for a delegated change: run the brief's spec against a
# detached worktree at base and one at head, check the guards, the proves and
# the diff, then print one JSON line.
#
#   scripts/verify.sh --base <ref> --head <ref> --spec <file>
#   scripts/verify.sh --self-test
#   scripts/verify.sh --help
#
# The spec is bash, sourced here, and calls:
#   path '<glob>'             allowed path glob (repeatable)
#   max_files <n>             diff budget
#   guard '<command>' <exit>  must exit <exit> at base and at head
#   prove '<command>' <exit> '<substring>'
#                             must exit <exit> and contain the substring at
#                             head, and differ from its base output
#
# Exit: 0 pass, 1 a check failed, 2 usage or spec error.
# Never touches the working tree, the index or a commit.
set -u

me=${0##*/}

usage() {
  cat <<'EOF'
usage: verify.sh --base <ref> --head <ref> --spec <file>
       verify.sh --self-test
       verify.sh --help

The spec is bash, sourced by verify.sh; it calls path '<glob>',
max_files <n>, guard '<command>' <exit> and prove '<command>' <exit>
'<substring>'.

Exit 0 pass, 1 a check failed, 2 usage or spec error.
EOF
}

usage_error() {
  echo "$me: $*" >&2
  usage >&2
  exit 2
}

# ---------------------------------------------------------------- spec state
# Parallel indexed arrays keep this bash 3.2 safe: no mapfile, no -A, and no
# expansion of a possibly empty array under set -u.
path_glob=()
path_n=0
max_files_set=0
max_files_val=0
guard_cmd=()
guard_rc=()
guard_n=0
prove_cmd=()
prove_rc=()
prove_want=()
prove_n=0

path() {
  [ $# -eq 1 ] || spec_error "path needs one glob, got $#"
  path_glob[path_n]=$1
  path_n=$((path_n + 1))
}

max_files() {
  [ $# -eq 1 ] || spec_error "max_files needs one integer, got $#"
  case $1 in
    ''|*[!0-9]*) spec_error "max_files: not a non-negative integer: $1" ;;
  esac
  max_files_set=1
  max_files_val=$1
}

guard() {
  [ $# -eq 2 ] || spec_error "guard needs <command> <exit>, got $#"
  case $2 in
    ''|*[!0-9]*) spec_error "guard exit: not a non-negative integer: $2" ;;
  esac
  guard_cmd[guard_n]=$1
  guard_rc[guard_n]=$2
  guard_n=$((guard_n + 1))
}

prove() {
  [ $# -eq 3 ] || spec_error "prove needs <command> <exit> <substring>, got $#"
  case $2 in
    ''|*[!0-9]*) spec_error "prove exit: not a non-negative integer: $2" ;;
  esac
  prove_cmd[prove_n]=$1
  prove_rc[prove_n]=$2
  prove_want[prove_n]=$3
  prove_n=$((prove_n + 1))
}

spec_error() {
  echo "$me: spec: $*" >&2
  exit 2
}

# ---------------------------------------------------------------- utilities
json_escape() {
  printf '%s' "$1" | sed -e 's/\\/\\\\/g' -e 's/"/\\"/g' | tr '\n\t' '  '
}

trim() {
  printf '%s' "$1" | sed -e 's/^[[:space:]]*//' -e 's/[[:space:]]*$//'
}

run_in() { # <worktree> <command>; sets RUN_OUT and RUN_RC
  RUN_OUT=$(cd "$1" && bash -c "$2" 2>&1)
  RUN_RC=$?
}

# ---------------------------------------------------------------- self-test
self_test() {
  st_tmp=$(mktemp -d "${TMPDIR:-/tmp}/verify-selftest.XXXXXX") || {
    echo "$me: cannot create a temp dir" >&2
    exit 2
  }
  st_pass=0
  st_fail=0
  st_repo=$st_tmp/repo

  st_cleanup() {
    rm -rf "$st_tmp"
  }
  trap st_cleanup EXIT
  trap 'st_cleanup; exit 130' INT TERM

  mkdir -p "$st_repo"
  (
    cd "$st_repo" || exit 1
    git init -q
    git config user.email selftest@example.com
    git config user.name selftest
    git config commit.gpgsign false
    printf 'hello\n' >file.txt
    git add -A
    git commit -q -m base
  ) || {
    echo "$me: self-test could not build its fixture repo" >&2
    exit 2
  }
  st_base=$(git -C "$st_repo" rev-parse HEAD)

  (
    cd "$st_repo" || exit 1
    printf 'bye\n' >file.txt
    printf 'only at head\n' >only-head.txt
    git add -A
    git commit -q -m head
  )
  st_head=$(git -C "$st_repo" rev-parse HEAD)

  (
    cd "$st_repo" || exit 1
    printf 'outside\n' >other.txt
    git add -A
    git commit -q -m outside
  )
  st_outside=$(git -C "$st_repo" rev-parse HEAD)

  (
    cd "$st_repo" || exit 1
    printf 'bye again\n' >file.txt
    printf 'outside again\n' >other.txt
    git add -A
    git commit -q -m budget
  )
  st_budget=$(git -C "$st_repo" rev-parse HEAD)

  st_spec_ok=$st_tmp/ok.spec
  cat >"$st_spec_ok" <<'EOF'
path 'file.txt'
path 'only-head.txt'
max_files 2
guard 'test -f file.txt' 0
prove 'cat file.txt' 0 'bye'
EOF

  st_spec_ok_only=$st_tmp/ok-only.spec
  cat >"$st_spec_ok_only" <<'EOF'
path 'file.txt'
max_files 5
guard 'test -f file.txt' 0
guard 'test -f .git' 0
EOF

  st_spec_budget=$st_tmp/budget.spec
  cat >"$st_spec_budget" <<'EOF'
path 'file.txt'
path 'other.txt'
max_files 1
guard 'test -f file.txt' 0
EOF

  st_spec_guard_base=$st_tmp/guard-base.spec
  cat >"$st_spec_guard_base" <<'EOF'
path 'file.txt'
path 'only-head.txt'
max_files 5
guard 'test -f only-head.txt' 0
EOF

  st_spec_prove_same=$st_tmp/prove-same.spec
  cat >"$st_spec_prove_same" <<'EOF'
path 'file.txt'
max_files 5
prove 'printf same' 0 'same'
EOF

  st_spec_prove_wrong=$st_tmp/prove-wrong.spec
  cat >"$st_spec_prove_wrong" <<'EOF'
path 'file.txt'
max_files 5
prove 'cat file.txt' 0 'nope'
EOF

  st_self=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)/$(basename -- "$0")

  # <name> <want-exit> <base> <head> <spec>
  st_case() {
    st_name=$1
    st_want=$2
    st_b=$3
    st_h=$4
    st_spec=$5
    (
      cd "$st_repo" || exit 99
      bash "$st_self" --base "$st_b" --head "$st_h" --spec "$st_spec"
    ) >"$st_tmp/out.log" 2>&1
    st_got=$?
    if [ "$st_got" -eq "$st_want" ]; then
      echo "selftest: $st_name ... PASS"
      st_pass=$((st_pass + 1))
    else
      echo "selftest: $st_name ... FAIL (exit $st_got, want $st_want)"
      sed -e 's/^/  /' "$st_tmp/out.log" | tail -n 8
      st_fail=$((st_fail + 1))
    fi
  }

  st_case 'clean change passes' 0 "$st_base" "$st_head" "$st_spec_ok"
  st_case 'no-op diff rejected' 1 "$st_head" "$st_head" "$st_spec_ok_only"
  st_case 'path outside allowed rejected' 1 "$st_base" "$st_outside" "$st_spec_ok_only"
  st_case 'diff over max_files rejected' 1 "$st_base" "$st_budget" "$st_spec_budget"
  st_case 'guard failing at base rejected' 1 "$st_base" "$st_head" "$st_spec_guard_base"
  st_case 'prove identical at base and head rejected' 1 "$st_base" "$st_head" "$st_spec_prove_same"
  st_case 'prove missing substring rejected' 1 "$st_base" "$st_head" "$st_spec_prove_wrong"

  echo "selftest: $st_pass passed, $st_fail failed"
  [ "$st_fail" -eq 0 ]
}

# ---------------------------------------------------------------- arguments
base_ref=
head_ref=
spec_file=

if [ $# -eq 0 ]; then
  usage_error 'no arguments'
fi

while [ $# -gt 0 ]; do
  case $1 in
    --base)
      [ $# -ge 2 ] || usage_error '--base needs a ref'
      base_ref=$2
      shift 2
      ;;
    --head)
      [ $# -ge 2 ] || usage_error '--head needs a ref'
      head_ref=$2
      shift 2
      ;;
    --spec)
      [ $# -ge 2 ] || usage_error '--spec needs a file'
      spec_file=$2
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
    *)
      usage_error "unknown argument: $1"
      ;;
  esac
done

[ -n "$base_ref" ] || usage_error '--base is required'
[ -n "$head_ref" ] || usage_error '--head is required'
[ -n "$spec_file" ] || usage_error '--spec is required'
[ -f "$spec_file" ] || usage_error "spec not found: $spec_file"

repo_root=$(git rev-parse --show-toplevel 2>/dev/null) ||
  usage_error 'not inside a git repository'

base_sha=$(git -C "$repo_root" rev-parse --verify --quiet "$base_ref^{commit}") ||
  usage_error "not a commit: $base_ref"
head_sha=$(git -C "$repo_root" rev-parse --verify --quiet "$head_ref^{commit}") ||
  usage_error "not a commit: $head_ref"

# ------------------------------------------------------------------- worktrees
tmp=$(mktemp -d "${TMPDIR:-/tmp}/verify.XXXXXX") || usage_error 'cannot create a temp dir'
base_wt=$tmp/base
head_wt=$tmp/head
cleaned=0

cleanup() {
  [ "$cleaned" -eq 0 ] || return 0
  cleaned=1
  trap - EXIT INT TERM
  if [ -d "$base_wt" ]; then
    git -C "$repo_root" worktree remove --force "$base_wt" >/dev/null 2>&1 ||
      rm -rf "$base_wt"
  fi
  if [ -d "$head_wt" ]; then
    git -C "$repo_root" worktree remove --force "$head_wt" >/dev/null 2>&1 ||
      rm -rf "$head_wt"
  fi
  rm -rf "$tmp"
}

on_signal() {
  cleanup
  exit 130
}

trap cleanup EXIT
trap on_signal INT TERM

git -C "$repo_root" worktree add -q --detach "$base_wt" "$base_sha" >/dev/null 2>&1 || {
  echo "$me: cannot create a worktree at $base_ref" >&2
  exit 2
}
git -C "$repo_root" worktree add -q --detach "$head_wt" "$head_sha" >/dev/null 2>&1 || {
  echo "$me: cannot create a worktree at $head_ref" >&2
  exit 2
}

# ---------------------------------------------------------------------- spec
# shellcheck source=/dev/null
. "$spec_file" || spec_error "cannot source $spec_file"

[ "$path_n" -ge 1 ] || spec_error 'no path glob declared'
[ "$max_files_set" -eq 1 ] || spec_error 'max_files not declared'

# --------------------------------------------------------------------- checks
fail=0
failed=()

fail_check() {
  fail=$((fail + 1))
  failed[fail]=$1
  echo "FAIL $1"
}

# guards at base, then at head
i=0
while [ "$i" -lt "$guard_n" ]; do
  run_in "$base_wt" "${guard_cmd[$i]}"
  if [ "$RUN_RC" -eq "${guard_rc[$i]}" ]; then
    echo "ok guard base: ${guard_cmd[$i]} (exit $RUN_RC)"
  else
    fail_check "guard base: ${guard_cmd[$i]} exited $RUN_RC, want ${guard_rc[$i]}"
  fi
  i=$((i + 1))
done

i=0
while [ "$i" -lt "$guard_n" ]; do
  run_in "$head_wt" "${guard_cmd[$i]}"
  if [ "$RUN_RC" -eq "${guard_rc[$i]}" ]; then
    echo "ok guard head: ${guard_cmd[$i]} (exit $RUN_RC)"
  else
    fail_check "guard head: ${guard_cmd[$i]} exited $RUN_RC, want ${guard_rc[$i]}"
  fi
  i=$((i + 1))
done

# proves at head, then at base for the different-output requirement
i=0
while [ "$i" -lt "$prove_n" ]; do
  run_in "$head_wt" "${prove_cmd[$i]}"
  head_rc=$RUN_RC
  head_out=$RUN_OUT
  run_in "$base_wt" "${prove_cmd[$i]}"
  base_rc=$RUN_RC
  base_out=$RUN_OUT

  want=${prove_rc[$i]}
  needle=${prove_want[$i]}
  if [ "$head_rc" -ne "$want" ]; then
    fail_check "prove: ${prove_cmd[$i]} exited $head_rc at head, want $want"
  elif [ "${head_out#*"$needle"}" = "$head_out" ]; then
    fail_check "prove: ${prove_cmd[$i]} output at head lacks '$needle'"
  elif [ "$base_out" = "$head_out" ]; then
    fail_check "prove: ${prove_cmd[$i]} output identical at base and head (base exit $base_rc)"
  else
    echo "ok prove: ${prove_cmd[$i]} (exit $head_rc, contains '$needle', changed from base)"
  fi
  i=$((i + 1))
done

# diff budget and allowed paths
diff_list=$tmp/changed.txt
git -C "$repo_root" diff --name-only "$base_sha" "$head_sha" >"$diff_list" 2>/dev/null ||
  fail_check 'diff: git diff failed'

files_changed=$(wc -l <"$diff_list" | tr -d ' ')
files_changed=${files_changed:-0}

if git -C "$repo_root" diff --quiet "$base_sha" "$head_sha" 2>/dev/null; then
  fail_check 'diff: empty (no change between base and head)'
fi

if [ "$files_changed" -gt "$max_files_val" ]; then
  fail_check "diff: $files_changed files changed, budget $max_files_val"
fi

i=0
while IFS= read -r changed || [ -n "$changed" ]; do
  [ -n "$changed" ] || continue
  matched=0
  j=0
  while [ "$j" -lt "$path_n" ]; do
    # the spec globs on purpose, so the pattern is not quoted
    # shellcheck disable=SC2254
    case $changed in
      ${path_glob[$j]})
        matched=1
        ;;
    esac
    j=$((j + 1))
  done
  if [ "$matched" -eq 0 ]; then
    fail_check "diff: $changed is outside the allowed paths"
  fi
  i=$((i + 1))
done <"$diff_list"

echo "diff: $files_changed file(s), budget $max_files_val, $( [ "$path_n" -eq 1 ] && echo "$path_n glob" || echo "$path_n globs")"

if [ "$fail" -eq 0 ]; then
  ok=true
else
  ok=false
fi

# ----------------------------------------------------------------------- json
failed_json=''
i=1
while [ "$i" -le "$fail" ]; do
  if [ -n "$failed_json" ]; then
    failed_json="$failed_json,"
  fi
  failed_json="$failed_json\"$(json_escape "${failed[$i]}")\""
  i=$((i + 1))
done

printf '{"base":"%s","head":"%s","ok":%s,"files_changed":%s,"guards":%s,"proves":%s,"failed":[%s]}\n' \
  "$(json_escape "$base_ref")" "$(json_escape "$head_ref")" "$ok" \
  "$files_changed" "$guard_n" "$prove_n" "$failed_json"

[ "$ok" = true ] && exit 0
exit 1
