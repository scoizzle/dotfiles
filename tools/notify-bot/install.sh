#!/bin/sh
# Build notify-bot as a native AOT binary in a stable location, falling back to
# a self-contained single file when the native toolchain is missing.
# Usage: ./install.sh [runtime-identifier]
# Runtime identifiers look like osx-arm64, linux-x64 or linux-arm64.
set -eu

here=$(cd -- "$(dirname -- "$0")" && pwd)
# Run from here so another directory's global.json cannot select the SDK.
cd "$here"

dotnet_cmd=${DOTNET:-dotnet}
command -v "$dotnet_cmd" >/dev/null 2>&1 || dotnet_cmd="$HOME/.dotnet/dotnet"

rid=${1:-}
if [ -z "$rid" ]; then
    rid=$("$dotnet_cmd" --info | awk -F': *' '/^ *RID:/{print $2; exit}')
fi
if [ -z "$rid" ]; then
    echo "install.sh: could not detect a runtime identifier; pass one, for example osx-arm64" >&2
    exit 1
fi

out=${NOTIFY_BOT_OUT:-$HOME/.local/bin}
mkdir -p "$out"

mode="native AOT"
if ! "$dotnet_cmd" publish notify-bot.cs \
    -c Release \
    -r "$rid" \
    -p:PublishAot=true \
    -p:DebugType=None \
    -o "$out"; then
    mode="self-contained single file"
    echo "install.sh: native AOT failed, falling back to $mode" >&2
    rm -f "$out/notify-bot" "$out/notify-bot.exe"
    rm -rf "$out/notify-bot.dSYM"
    "$dotnet_cmd" publish notify-bot.cs \
        -c Release \
        -r "$rid" \
        --self-contained true \
        -p:PublishAot=false \
        -p:PublishSingleFile=true \
        -p:DebugType=None \
        -o "$out"
fi

rm -rf "$out/notify-bot.dSYM"
rm -f "$out/notify-bot.pdb"
echo "installed $out/notify-bot ($rid, $mode)"
