#!/bin/sh
# Install the .NET pieces Roslynk needs, without sudo and without touching
# shell rc files or agent config.
#
#   ./tools/setup-dotnet.sh          install what is missing
#   ./tools/setup-dotnet.sh --check  change nothing; exit 1 if anything is missing
#
# Pieces: dotnetup at ~/.dotnetup, .NET SDK channel 10.0, and the Roslynk
# global tool at ~/.dotnet/tools/roslynk. Roslynk targets net10.0, so 10.0 is
# the SDK channel it needs. dotnetup runs the SDK it manages
# (`dotnetup dotnet -- ...`), so this never edits PATH or a shell rc.
#
# Roslynk's shim needs DOTNET_ROOT when T3 Code launches it without dotnet on
# PATH, so the printed T3 entry carries that root in env.
#
# T3 Code owns the MCP registration, so this prints the entry instead of
# writing config.
set -eu

export DOTNET_CLI_TELEMETRY_OPTOUT=1
# dotnetup runs the managed SDK from the current directory, so a project
# global.json (such as tools/notify-bot's SDK 11 pin) must not select it.
cd "$HOME"

dotnetup="$HOME/.dotnetup/dotnetup"
roslynk="$HOME/.dotnet/tools/roslynk"

check=0
case "${1:-}" in
  "") ;;
  --check) check=1 ;;
  *) echo "usage: $0 [--check]" >&2; exit 2 ;;
esac

die() { echo "$0: $*" >&2; exit 1; }

run() {
  if ! "$@"; then die "failed: $*"; fi
}

# dotnetup's own dotnet, so the managed SDK is used without a PATH change.
sdk_present() {
  [ -x "$dotnetup" ] || return 1
  "$dotnetup" dotnet -- --list-sdks 2>/dev/null | grep -q '^10\.'
}

tool_installed() { [ -x "$roslynk" ]; }

# The dotnet root dotnetup manages, derived from the SDK it reports.
dotnet_root() {
  base=$("$dotnetup" dotnet -- --info 2>/dev/null | sed -n 's/^ *Base Path: *//p' | head -1)
  [ -n "$base" ] || die "could not derive the dotnet root from dotnetup dotnet -- --info"
  printf '%s\n' "${base%/sdk/*}"
}

if [ "$check" -eq 1 ]; then
  missing=0
  if [ ! -x "$dotnetup" ]; then
    echo "missing: dotnetup ($dotnetup)" >&2
    missing=1
  fi
  if ! sdk_present; then
    echo "missing: .NET SDK 10.0" >&2
    missing=1
  fi
  if ! tool_installed; then
    echo "missing: Roslynk global tool ($roslynk)" >&2
    missing=1
  fi
  [ "$missing" -eq 0 ] || exit 1
  echo "all present: dotnetup, .NET SDK 10.0, $roslynk"
  exit 0
fi

if [ ! -x "$dotnetup" ]; then
  echo "installing dotnetup into $HOME/.dotnetup"
  if ! curl -fsSL https://aka.ms/dotnetup/get-dotnetup.sh | bash; then
    die "failed to install dotnetup (curl -fsSL https://aka.ms/dotnetup/get-dotnetup.sh | bash)"
  fi
  [ -x "$dotnetup" ] || die "dotnetup did not appear at $dotnetup"
fi

if ! sdk_present; then
  echo "installing .NET SDK 10.0"
  run "$dotnetup" sdk install 10.0
  sdk_present || die ".NET SDK 10.0 still missing after sdk install 10.0"
fi

if tool_installed; then
  echo "updating the Roslynk global tool"
  run "$dotnetup" dotnet -- tool update --global Roslynk
else
  echo "installing the Roslynk global tool"
  run "$dotnetup" dotnet -- tool install --global Roslynk
fi

tool_installed ||
  die "Roslynk is not executable at $roslynk; check dotnetup dotnet -- tool list --global"

root=$(dotnet_root)

cat <<EOF
Roslynk is ready. Register it with T3 Code (t3_mcp_server_update):

{
  "name": "roslynk",
  "server": {
    "command": "$roslynk",
    "args": ["stdio"],
    "env": { "DOTNET_ROOT": "$root" }
  }
}
EOF
