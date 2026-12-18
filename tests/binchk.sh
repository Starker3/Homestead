#!/usr/bin/env bash
#
# Resolve every Jellyfin/MediaBrowser member the built plugin references against Jellyfin
# 12.4.0 (C-1008). Homestead: 12.4.0 is the only server this copy targets.
#
#   tests/binchk.sh                      # the versions below
#   tests/binchk.sh 10.11.11 12.0.0      # others
#   PLUGIN=path/to/Jellyfin.Plugin.Homestead.dll tests/binchk.sh
#
# Not part of tests/run.sh, deliberately: it has to restore the Jellyfin packages for each
# version, which needs the network the first time (they are cached after). CI runs it as a
# separate step. Bump the first default when a newer 10.11 patch appears; it is the one
# that is allowed to go stale, 12.0 is the line that will be dropped on.
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

VERSIONS=("$@")
[ ${#VERSIONS[@]} -eq 0 ] && VERSIONS=(12.4.0)
PLUGIN="${PLUGIN:-bin/Release/net10.0/Jellyfin.Plugin.Homestead.dll}"

if [ -z "${SKIP_BUILD:-}" ] && [ -z "${PLUGIN_GIVEN:-}" ]; then
    dotnet build -c Release --nologo -v q >/dev/null || { echo "build FAILED"; exit 1; }
fi

WORK="${TMPDIR:-/tmp}/homestead-binchk"
rm -rf "$WORK"; mkdir -p "$WORK"
dotnet build tests/binchk/binchk.csproj -c Release --nologo -v q -o "$WORK/tool" >/dev/null || { echo "binchk build FAILED"; exit 1; }

FAILED=0
for v in "${VERSIONS[@]}"; do
    echo "── $PLUGIN against Jellyfin $v"
    dotnet publish tests/binchk/pkgs/pkgs.csproj -c Release --nologo -v q -p:JfVersion="$v" -o "$WORK/$v" >/dev/null \
        || { echo "  could not restore Jellyfin $v (network?)"; FAILED=1; continue; }
    dotnet "$WORK/tool/binchk.dll" "$PLUGIN" "$WORK/$v" || FAILED=1
done
exit $FAILED
