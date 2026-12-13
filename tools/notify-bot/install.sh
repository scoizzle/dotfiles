#!/bin/sh
# Build notify-bot as a self-contained binary in a stable location.
# Usage: ./install.sh [runtime-identifier]
# Runtime identifiers look like osx-arm64, linux-x64 or linux-arm64.
set -eu

here=$(cd -- "$(dirname -- "$0")" && pwd)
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

"$dotnet_cmd" publish "$here/notify-bot.cs" \
    -c Release \
    -r "$rid" \
    --self-contained true \
    -p:PublishSingleFile=true \
    -p:DebugType=None \
    -o "$out"

rm -rf "$out/notify-bot.dSYM"
echo "installed $out/notify-bot ($rid)"
