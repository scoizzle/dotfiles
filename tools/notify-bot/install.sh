#!/bin/sh
# Build notify-bot as a native AOT binary in a stable location, falling back to
# a self-contained single file when the native toolchain is missing.
# Usage: ./install.sh [runtime-identifier]
# Runtime identifiers look like osx-arm64, linux-x64 or linux-arm64.
set -eu

caller=$(pwd)

# Resolve caller-relative locations before changing directory, so a relative
# NOTIFY_BOT_OUT or DOTNET means the directory the caller ran from.
out=${NOTIFY_BOT_OUT:-$HOME/.local/bin}
case $out in
    /*) ;;
    *) out=$caller/$out ;;
esac

dotnet_cmd=${DOTNET:-dotnet}
case $dotnet_cmd in
    */*)
        case $dotnet_cmd in
            /*) ;;
            *) dotnet_cmd=$caller/$dotnet_cmd ;;
        esac
        ;;
esac
command -v "$dotnet_cmd" >/dev/null 2>&1 || dotnet_cmd="$HOME/.dotnet/dotnet"

here=$(cd -- "$(dirname -- "$0")" && pwd)
# Run from here so the repo's global.json selects the SDK, not the caller's.
cd "$here"

rid=${1:-}
if [ -z "$rid" ]; then
    rid=$("$dotnet_cmd" --info | awk -F': *' '/^ *RID:/{print $2; exit}')
fi
if [ -z "$rid" ]; then
    echo "install.sh: could not detect a runtime identifier; pass one, for example osx-arm64" >&2
    exit 1
fi

mkdir -p "$out"

# Publish into a temporary directory on the same filesystem and move the
# binary into place only after a successful build, so a failed update leaves
# the working binary untouched.
work=$(mktemp -d "$out/.notify-bot-install.XXXXXX")
cleanup() { rm -rf "$work"; }
trap cleanup EXIT HUP INT TERM

mode="native AOT"
if "$dotnet_cmd" publish notify-bot.cs \
    -c Release \
    -r "$rid" \
    -p:PublishAot=true \
    -p:DebugType=None \
    -o "$work/aot"; then
    built=$work/aot/notify-bot
    [ -f "$built" ] || built=$work/aot/notify-bot.exe
else
    mode="self-contained single file"
    echo "install.sh: native AOT failed, falling back to $mode" >&2
    "$dotnet_cmd" publish notify-bot.cs \
        -c Release \
        -r "$rid" \
        --self-contained true \
        -p:PublishAot=false \
        -p:PublishSingleFile=true \
        -p:DebugType=None \
        -o "$work/fallback"
    built=$work/fallback/notify-bot
    [ -f "$built" ] || built=$work/fallback/notify-bot.exe
fi

if [ ! -f "$built" ]; then
    echo "install.sh: publish produced no binary; the installed binary is unchanged" >&2
    exit 1
fi

name=$(basename "$built")
mv -f "$built" "$out/$name"
rm -rf "$out/notify-bot.dSYM"
rm -f "$out/notify-bot.pdb"
echo "installed $out/$name ($rid, $mode)"
