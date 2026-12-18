#!/usr/bin/env bash
#
# Homestead: build and package Jellyfin.Plugin.Homestead for Jellyfin 12.4.0 (net10.0).
# Run on the build host from the repository root. The build runs in a throwaway
# .NET 10 SDK container; zip and checksums run on the host.
#
#   build/package.sh <out-dir>
#
# Produces <out-dir>/Jellyfin.Plugin.Homestead_<x.y.z>.zip (the DLL plus meta.json, flat, as
# release.yml packages the DLL) and .md5 / .sha256 files beside it. meta.json carries
# "autoUpdate": false so Jellyfin never replaces this build from a repository.
set -euo pipefail
OUT="${1:?usage: build/package.sh <out-dir>}"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# One version, the project's <Version>: the zip's name and the zipped meta.json's "version" are
# both taken from it. A version written here by hand fell behind the project twice and wrote
# over a frozen release's zip (1.1.2.1 and 1.1.2.2, 8 Dec). A zip that is already there is
# never replaced unless FORCE=1 is set on purpose.
#
# Three-part versions (owner, 8 Dec, from 1.1.3): people see x.y.z; Jellyfin needs four parts, so
# the project, the assembly and meta.json say x.y.z.0 and the fourth part is never anything else.
# The zip is named with the three parts. The project's <InformationalVersion> (what Homestead's
# settings page shows) must be those three parts.
VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$ROOT/Jellyfin.Plugin.Homestead.csproj" | head -1)"
[ -n "$VERSION" ] || { echo "no <Version> in Jellyfin.Plugin.Homestead.csproj"; exit 1; }
echo "$VERSION" | grep -Eq '^[0-9]+\.[0-9]+\.[0-9]+\.0$' || { echo "<Version> $VERSION: must be x.y.z.0 (the fourth part is always 0)"; exit 1; }
SHOWN="${VERSION%.0}"
INFO="$(sed -n 's:.*<InformationalVersion>\(.*\)</InformationalVersion>.*:\1:p' "$ROOT/Jellyfin.Plugin.Homestead.csproj" | head -1)"
[ "$INFO" = "$SHOWN" ] || { echo "<InformationalVersion> $INFO: must be $SHOWN"; exit 1; }
NAME="Jellyfin.Plugin.Homestead_${SHOWN}.zip"
if [ -e "$OUT/$NAME" ] && [ "${FORCE:-0}" != "1" ]; then
    echo "$OUT/$NAME is already there: a release's zip is never replaced (FORCE=1 to do it on purpose)"
    exit 1
fi

docker run --rm --name homestead-build --memory 3g --cpus 4 \
    -e NUGET_PACKAGES=/src/.nuget -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 \
    -v "$(dirname "$ROOT")":/src -w "/src/$(basename "$ROOT")" \
    mcr.microsoft.com/dotnet/sdk:10.0 \
    bash -c 'rm -rf bin/Release obj/Release && dotnet build -c Release -warnaserror --nologo -v q'

DLL="$ROOT/bin/Release/net10.0/Jellyfin.Plugin.Homestead.dll"
[ -f "$DLL" ] || { echo "no DLL at $DLL"; exit 1; }

STAGE="$(mktemp -d)"
cp "$DLL" "$STAGE/"
sed "s|\"version\": *\"[^\"]*\"|\"version\": \"$VERSION\"|" "$ROOT/build/meta.json" > "$STAGE/meta.json"
grep -q "\"version\": \"$VERSION\"" "$STAGE/meta.json" || { echo "meta.json has no version to set"; exit 1; }
mkdir -p "$OUT"
rm -f "$OUT/$NAME"
# -X: no extra file attributes; fixed mtimes so the zip does not depend on when it was made.
touch -d '2026-11-14 00:00:00' "$STAGE/Jellyfin.Plugin.Homestead.dll" "$STAGE/meta.json"
(cd "$STAGE" && zip -X -q "$OUT/$NAME" Jellyfin.Plugin.Homestead.dll meta.json)
rm -rf "$STAGE"

(cd "$OUT" && md5sum "$NAME" > "$NAME.md5" && sha256sum "$NAME" > "$NAME.sha256")
sha256sum "$DLL" | sed "s|$ROOT/||"
cat "$OUT/$NAME.md5" "$OUT/$NAME.sha256"
