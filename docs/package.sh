#!/usr/bin/env bash
# Packs a release for Jellyfin's plugin catalogue: a zip and a manifest.json that lists it on
# top of the versions already published. Usage: docs/package.sh "What changed" [output folder]
# Attach both files to a GitHub release tagged v<version>; Jellyfin reads the manifest from
# https://github.com/Stayingfalse/jellyfin-plugin-embybridge/releases/latest/download/manifest.json
set -euo pipefail
cd "$(dirname "$0")/.."
changelog=$1
out=$(realpath -m "${2:-dist}")
repo=https://github.com/Stayingfalse/jellyfin-plugin-embybridge
: "${DOWNLOADS:=$repo/releases/download}" "${PUBLISHED:=$repo/releases/latest/download/manifest.json}"
version=$(jq -r .version meta.json)
zip=emby-bridge_$version.zip

rm -rf "$out/build" "$out/$zip"
dotnet publish Jellyfin.Plugin.EmbyBridge -c Release -o "$out/build" --nologo -v quiet
(cd "$out/build" && python3 -m zipfile -c "$out/$zip" Jellyfin.Plugin.EmbyBridge.dll)
rm -rf "$out/build"

# Only a missing manifest means "first release"; any other failure must not drop old versions.
status=$(curl -sSL -o "$out/previous.json" -w '%{http_code}' "$PUBLISHED")
case $status in
    200) ;;
    404) echo '[]' > "$out/previous.json" ;;
    *) echo "Could not read the published manifest ($status)" >&2; exit 1 ;;
esac

jq --slurpfile old "$out/previous.json" --arg changelog "$changelog" \
    --arg url "$DOWNLOADS/v$version/$zip" --arg sum "$(md5sum "$out/$zip" | cut -d' ' -f1)" \
    --arg now "$(date -u +%FT%TZ)" '
    [{guid, name, overview, description, owner, category,
      versions: ([{version, changelog: $changelog, targetAbi, sourceUrl: $url, checksum: $sum, timestamp: $now}]
        + [$old[0][0].versions[]? | select(.version != $v)])}]' --arg v "$version" meta.json > "$out/manifest.json"
rm "$out/previous.json"
echo "$out/$zip"
echo "$out/manifest.json"
