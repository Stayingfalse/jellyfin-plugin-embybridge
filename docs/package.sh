#!/usr/bin/env bash
# Packs a release for Jellyfin's plugin catalogue: a zip and a manifest.json that lists it on
# top of the versions already there. Usage: docs/package.sh "What changed" [output folder]
# Commit and push the result: Jellyfin reads releases/manifest.json from this branch.
set -euo pipefail
cd "$(dirname "$0")/.."
changelog=$1
out=$(realpath -m "${2:-releases}")
: "${DOWNLOADS:=https://raw.githubusercontent.com/Stayingfalse/jellyfin-plugin-embybridge/claude/jellyfin-12.4/releases}"
mkdir -p "$out"
version=$(jq -r .version meta.json)
zip=emby-bridge_$version.zip

rm -rf "$out/build" "$out/$zip"
dotnet publish Jellyfin.Plugin.EmbyBridge -c Release -o "$out/build" --nologo -v quiet
(cd "$out/build" && python3 -m zipfile -c "$out/$zip" Jellyfin.Plugin.EmbyBridge.dll)
rm -rf "$out/build"

[ -f "$out/manifest.json" ] || echo '[]' > "$out/manifest.json"
mv "$out/manifest.json" "$out/previous.json"
jq --slurpfile old "$out/previous.json" --arg changelog "$changelog" \
    --arg url "$DOWNLOADS/$zip" --arg sum "$(md5sum "$out/$zip" | cut -d' ' -f1)" \
    --arg now "$(date -u +%FT%TZ)" '
    [{guid, name, overview, description, owner, category,
      versions: ([{version, changelog: $changelog, targetAbi, sourceUrl: $url, checksum: $sum, timestamp: $now}]
        + [$old[0][0].versions[]? | select(.version != $v)])}]' --arg v "$version" meta.json > "$out/manifest.json"
rm "$out/previous.json"
echo "$out/$zip"
echo "$out/manifest.json"
