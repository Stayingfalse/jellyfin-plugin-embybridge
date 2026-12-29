#!/usr/bin/env bash
# Runs the built plugin in a real Jellyfin against a mock Emby, on a network without internet access.
# Needs docker, dotnet and jq. KEEP=1 leaves the containers; INSPECT=1 has Jellyfin inspect the files itself;
# UPGRADE=releases/x.zip syncs with that version first.
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
image=${JELLYFIN_IMAGE:-lscr.io/linuxserver/jellyfin:12.4ubu2604-ls65}
mock_image=${MOCK_IMAGE:-ghcr.io/alexta69/metube:2026.12.25} # anything with python3
id=embybridge-test-$$
work=$(mktemp -d)
cleanup() {
    rm -rf "$work"
    [[ -n ${KEEP:-} ]] && return
    docker rm -f -v "$id" "$id-emby" >/dev/null 2>&1 || true
    docker network rm "$id" >/dev/null 2>&1 || true
}
trap cleanup EXIT
check() {
    if [[ $2 == *"$3"* ]]; then
        echo "ok - $1"
    else
        echo "NOT OK - $1: expected '$3' in: ${2:0:900}"
        docker logs "$id" 2>&1 | grep -iE 'emby|\[ERR\]|exception' | tail -25
        exit 1
    fi
}

docker network create --internal "$id" >/dev/null
plugins=$work/jellyfin/config/data/plugins
mkdir -p "$plugins/EmbyBridge" "$work/emby"
cp "$root"/Jellyfin.Plugin.EmbyBridge/bin/Release/net10.0/Jellyfin.Plugin.EmbyBridge.dll "$root/meta.json" "$plugins/EmbyBridge/"
if [[ -n ${UPGRADE:-} ]]; then
    unzip -qo "$root/$UPGRADE" -d "$plugins/EmbyBridge"
fi
docker create --name "$id" --network "$id" --memory 3g "$image" >/dev/null
tar -C "$work/jellyfin" --owner=911 --group=911 -cf - config | docker cp - "$id:/"
docker start "$id" >/dev/null

# Sound and video to play. The titles in the tags are wrong on purpose: Emby's have to win.
ffmpeg() { docker exec -w /tmp "$id" /usr/lib/jellyfin-ffmpeg/ffmpeg -v error -y "$@"; }
ffmpeg -f lavfi -i sine=d=900 -metadata title='Tag title' -b:a 32k -ac 1 one.mp3
printf ';FFMETADATA1\ntitle=Tag title\n[CHAPTER]\nTIMEBASE=1/1\nSTART=0\nEND=300\ntitle=x\n[CHAPTER]\nTIMEBASE=1/1\nSTART=300\nEND=900\ntitle=y\n' >"$work/chapters"
docker cp "$work/chapters" "$id:/tmp/chapters"
ffmpeg -f lavfi -i sine=d=900 -i chapters -map_metadata 1 -c:a aac -b:a 32k -ac 1 -f mp4 one.m4b
ffmpeg -f lavfi -i testsrc=s=320x180:r=5:d=20 -c:v libx264 -preset ultrafast -pix_fmt yuv420p film.mp4
ffmpeg -f lavfi -i color=red:s=300x300 -frames:v 1 cover.jpg
for f in one.mp3 one.m4b film.mp4 cover.jpg; do docker cp "$id:/tmp/$f" "$work/emby/$f" 2>/dev/null; done
cp "$root/tests/emby.py" "$work/emby/"

ticks=9000000000
size() { stat -c %s "$work/emby/$1"; }
jq -n --argjson mp3 "$(size one.mp3)" --argjson m4b "$(size one.m4b)" --argjson ticks $ticks '
    def sound($file; $container; $codec; $size): {File: $file, Type: "Audio", View: "books", RunTimeTicks: $ticks, MediaSources: [{
        Id: "s", Container: $container, Size: $size, Bitrate: 32000, RunTimeTicks: $ticks,
        MediaStreams: [{Type: "Audio", Index: 0, Codec: $codec, Channels: 1, SampleRate: 44100, IsDefault: true}]}]};
    def mp3: sound("one.mp3"; "mp3"; "mp3"; $mp3);
    def m4b: sound("one.m4b"; "m4b"; "aac"; $m4b);
    def by($n): {AlbumArtists: [{Name: $n, Id: "a"}], Artists: [$n]};
    def album($id; $name): {Id: $id, Name: $name, Type: "MusicAlbum", View: "books", ImageTags: {Primary: "t"}};
    {views: [
        {Id: "films", Name: "Films", CollectionType: "movies"},
        {Id: "tv", Name: "TV", CollectionType: "tvshows"},
        {Id: "books", Name: "Audiobooks", CollectionType: "audiobooks"}],
     items: [
        {Id: "f1", Name: "Some Film", ProductionYear: 2001, Type: "Movie", View: "films", File: "film.mp4"},
        {Id: "t1", Name: "Some Show", ProductionYear: 2002, Type: "Series", View: "tv"},
        {Id: "e1", Name: "Pilot", SeriesId: "t1", SeriesName: "Some Show", ParentIndexNumber: 1, IndexNumber: 1, Type: "Episode", View: "tv", File: "film.mp4"},
        # One file with chapters; numbers in the title that Jellyfin takes for a part.
        album("b1"; "Catch-22 Part 1: Q&A/More?") + by("Ann Author") + {Overview: "About <one>.", ProductionYear: 1961, Genres: ["Satire"]},
        m4b + by("Ann Author") + {Id: "p1", Name: "Catch-22 Part 1", Album: "x", AlbumId: "b1", Composers: [{Name: "Nora Narrator"}],
            Chapters: [{StartPositionTicks: 0, Name: "Opening"}, {StartPositionTicks: 3000000000, Name: "The End", MarkerType: "Chapter"}]},
        # Parts, listed out of order, eleven of them, over two discs.
        album("b2"; "Long Book") + by("Bob Writer") + {Overview: "About two."},
        (range(11; 0; -1) as $n | mp3 + by("Bob Writer") + {Id: "q\($n)", Name: "Chapter \($n)", Album: "Long Book", AlbumId: "b2",
            ParentIndexNumber: (if $n > 6 then 2 else 1 end), IndexNumber: (if $n > 6 then $n - 6 else $n end)}),
        # No album at all, and no author.
        mp3 + {Id: "r1", Name: "Loose File"},
        # Same title and author as another one.
        album("b4"; "Twin") + by("Cat Copy"), mp3 + {Id: "w1", Name: "Twin", AlbumId: "b4"},
        album("b5"; "Twin") + by("Cat Copy"), mp3 + {Id: "w2", Name: "Twin", AlbumId: "b5"},
        # Grouped by name alone, without track numbers.
        (range(1; 3) as $n | mp3 + by("Dee") + {Id: "n\($n)", Name: "Part \($n)", Album: "Named"}),
        # Too long for a file name.
        mp3 + {Id: "l1", Name: ("Långt " * 60)}
    ]}' >"$work/emby/items.json"
docker create --name "$id-emby" --network "$id" --entrypoint python3 "$mock_image" /emby/emby.py >/dev/null
docker cp "$work/emby" "$id-emby:/emby"
docker start "$id-emby" >/dev/null
change() { # jq filter
    jq "$1" "$work/emby/items.json" >"$work/new" && mv "$work/new" "$work/emby/items.json" && docker cp "$work/emby/items.json" "$id-emby:/emby/items.json" 2>/dev/null
}

base=http://$(docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' "$id"):8096
token=
header() { echo "Authorization: MediaBrowser Client=\"test\", Device=\"test\", DeviceId=\"test\", Version=\"1\"${token:+, Token=\"$token\"}"; }
api() { curl -sS --noproxy '*' --max-time 60 -X "$1" "$base$2" -H "$(header)" ${3:+-H 'Content-Type: application/json' -d "$3"}; }
ready() { for _ in {1..120}; do [[ $(curl -s --noproxy '*' "$base$1") == "$2"* ]] && return; sleep 0.5; done; }
ready /Startup/User '{"Name"'
api POST /Startup/User '{"Name":"admin","Password":"test-password"}'
api POST /Startup/Complete
login=$(api POST /Users/AuthenticateByName '{"Username":"admin","Pw":"test-password"}')
token=$(jq -r .AccessToken <<<"$login") user=$(jq -r .User.Id <<<"$login")
if [[ -z ${UPGRADE:-} ]]; then
check "plugin loads" "$(api GET /Plugins | jq -c '.[] | select(.Name == "Emby Bridge") | [.Version, .Status]')" '["1.6.0.0","Active"]'
fi

plugin=c1be769acb4a4943bf0734785f6632ad sync=/config/data/embybridge
api GET /Plugins/$plugin/Configuration | jq -c --argjson details "$([[ -n ${INSPECT:-} ]] && echo false || echo true)" --arg url "http://$id-emby:8096" --arg sync $sync '. + {
    ServerUrl: $url, ServerSystemId: "mock", AccessToken: "token", LocalUserId: "u", SyncDirectory: $sync,
    SelectedLibraryIds: ["films", "tv", "books"], UseEmbyFileDetails: $details}' >"$work/config"
api POST /Plugins/$plugin/Configuration "$(cat "$work/config")"
task=$(api GET /ScheduledTasks | jq -r '.[] | select(.Key == "EmbyBridgeLibrarySync") | .Id')
scan=$(api GET /ScheduledTasks | jq -r '.[] | select(.Key == "RefreshLibrary") | .Id')
wait_for() { sleep 0.5; for _ in {1..240}; do [[ $(api GET "/ScheduledTasks/$1" | jq -r .State) == Idle ]] && return; sleep 0.25; done; echo "NOT OK - task never ended"; exit 1; }
run() { api POST "/ScheduledTasks/Running/$1"; wait_for "$1"; }
run "$task"
if [[ -n ${UPGRADE:-} ]]; then
    check "the earlier version wrote films and series only" "$(docker exec "$id" ls $sync | paste -sd,)" Movies,Shows
    docker cp "$root/Jellyfin.Plugin.EmbyBridge/bin/Release/net10.0/Jellyfin.Plugin.EmbyBridge.dll" "$id:/config/data/plugins/EmbyBridge/" 2>/dev/null
    docker restart "$id" >/dev/null
    base=http://$(docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' "$id"):8096
    ready /System/Info/Public '{"LocalAddress'
    run "$task"
fi
files() { docker exec "$id" sh -c "cd $sync && find $1 -name '*.strm' | sort"; }
check "films stay with films" "$(files Movies)" 'Movies/Some Film (2001)/Some Film (2001).strm'
check "and nothing else does" "$(files Movies | wc -l)" 1
check "series stay with series" "$(files Shows | wc -l)" 1
check "audiobooks have a folder of their own" "$(files Audiobooks | wc -l)" 18
check "parts are numbered in listening order" "$(files 'Audiobooks/Long*' | sed -n '7p;11p' | xargs -d '\n' -n1 basename | paste -sd,)" '007 - Chapter 7.strm,011 - Chapter 11.strm'

wait_for "$scan"
library() { # name type folder
    api POST "/Library/VirtualFolders?name=$1&collectionType=$2&refreshLibrary=false&paths=$sync/$3" \
        '{"LibraryOptions":{"EnableRealtimeMonitor":false,"EnableInternetProviders":false,"TypeOptions":[]}}'
}
library Films movies Movies; library TV tvshows Shows; library Audiobooks books Audiobooks
run "$scan"
view() { api GET "/UserViews?userId=$user" | jq -r --arg name "$1" '.Items[] | select(.Name == $name) | .Id'; }
in_library() { api GET "/Items?userId=$user&parentId=$(view "$1")&recursive=true&sortBy=SortName${2:-}"; }
# Jellyfin counts a library's own folder as part of it.
kinds() { in_library "$1" '&fields=Path' | jq -c --arg sync $sync '[.Items[] | select((.Path | rtrimstr("/") | split("/")[:-1] | join("/")) != $sync) | .Type] | group_by(.) | map("\(.[0]) \(length)")'; }
check "Films has only the film" "$(kinds Films)" '["Movie 1"]'
check "TV has only the series" "$(kinds TV)" '["Episode 1","Season 1","Series 1"]'
check "Audiobooks has only books" "$(kinds Audiobooks)" '["AudioBook 18","Folder 2"]'

book() { in_library Audiobooks "&fields=Overview,People,Genres,Chapters,Path" | jq -c --arg name "$1" ".Items[] | select(.Name == \$name) | $2"; }
one='Catch-22 Part 1: Q&A/More?'
check "a book has its details" "$(book "$one" '[.Type, .ProductionYear, .Overview, .Genres, .RunTimeTicks]')" '["AudioBook",1961,"About <one>.",["Satire"],9000000000]'
check "its author and narrator" "$(book "$one" '[.People[] | .Name + " " + .Type]')" '["Ann Author Author","Nora Narrator Narrator"]'
check "its chapters" "$(book "$one" '[.Chapters[] | [.StartPositionTicks, .Name]]')" '[[0,"Opening"],[3000000000,"The End"]]'
check "its cover" "$(book "$one" '.ImageTags | has("Primary")')" true
check "a book in parts is a folder" "$(book 'Long Book' '[.Type, .Overview, (.ImageTags | has("Primary"))]')" '["Folder","By Bob Writer.\n\nAbout two.",true]'
long=$(book 'Long Book' .Id | tr -d '"')
parts() { api GET "/Items?userId=$user&parentId=$long&sortBy=SortName" | jq -c '[.Items[].Name]'; }
check "with its parts in order" "$(parts)" '["Chapter 1","Chapter 2","Chapter 3","Chapter 4","Chapter 5","Chapter 6","Chapter 7","Chapter 8","Chapter 9","Chapter 10","Chapter 11"]'
check "two editions are both there" "$(in_library Audiobooks | jq '[.Items[] | select(.Name == "Twin")] | length')" 2
check "a file without a book is one" "$(book 'Loose File' .Type)" AudioBook

part=$(api GET "/Items?userId=$user&parentId=$long&sortBy=SortName" | jq -r '.Items[1].Id')
single=$(book "$one" .Id | tr -d '"')
info() { api POST "/Items/$1/PlaybackInfo?userId=$user" '{}'; }
check "Jellyfin knows the format" "$(info "$part" | jq -c '.MediaSources[0] | [.Container, .MediaStreams[0].Codec, .RunTimeTicks > 8990000000]')" '["mp3","mp3",true]'
check "players are not given the link" "$(info "$part" | grep -c 'EmbyBridge/Stream' || true)" 0
get() { curl -sS --noproxy '*' --max-time 60 -L -H "$(header)" "$base$1" "${@:2}"; }
same() { cmp "$work/out" "$work/emby/$1" && echo same; }
for which in "$part one.mp3" "$single one.m4b"; do
    read -r item file <<<"$which"
    info "$item" >/dev/null
    get "/Audio/$item/stream?static=true&mediaSourceId=$item" -o "$work/out"
    check "$file plays unchanged" "$(same "$file" 2>&1)" same
    check "$file can be jumped into" "$(get "/Audio/$item/stream?static=true&mediaSourceId=$item" -r 1000-1999 -o "$work/out" -w '%{http_code} %{size_download}')" '206 1000'
    get "/Audio/$item/universal?userId=$user&deviceId=test&container=mp3,m4b%7Caac,m4a%7Caac&audioCodec=aac&transcodingContainer=mp4&transcodingProtocol=http&enableRemoteMedia=true" -o "$work/out"
    check "$file plays as the web player asks" "$(same "$file" 2>&1)" same
done
get "/Audio/$single/stream.mp3?audioCodec=mp3&audioBitRate=64000&startTimeTicks=6000000000&deviceId=test&playSessionId=c" -o "$work/out"
docker cp "$work/out" "$id:/tmp/out" 2>/dev/null
check "it can be converted, from partway in" "$(docker exec "$id" /usr/lib/jellyfin-ffmpeg/ffprobe -v error -show_entries format=format_name,duration -of csv=p=0 /tmp/out)" 'mp3,30'
check "playing keeps Emby's title" "$(parts)" '["Chapter 1","Chapter 2"'
check "and the book's" "$(book "$one" '[.Name, .ProductionYear]')" "[\"$one\",1961]"
check "and its chapters" "$(book "$one" '[.Chapters[].Name]')" '["Opening","The End"]'
link=$(docker exec "$id" sh -c "cat '$sync/Audiobooks/Loose File/Loose File.strm'")
check "a link needs its signature" "$(get "$(sed 's/.*8096//; s/sig=./sig=/' <<<"$link")" -o /dev/null -w '%{http_code}')" 403

play="{\"ItemId\":\"$single\",\"MediaSourceId\":\"$single\",\"PlaySessionId\":\"s\",\"PositionTicks\":"
api POST /Sessions/Playing "${play}0}"; api POST /Sessions/Playing/Stopped "${play}4500000000}"
position() { api GET "/Items/$1?userId=$user" | jq -c '[.UserData.PlaybackPositionTicks, .UserData.Played]'; }
check "a book resumes where it stopped" "$(position "$single")" '[4500000000,false]'
check "and is offered to carry on with" "$(api GET "/UserItems/Resume?userId=$user&mediaTypes=Audio" | jq -r '.Items[].Name')" "$one"
api POST "/UserPlayedItems/$part?userId=$user" >/dev/null

asked() { docker exec "$id-emby" grep -c "$1" /emby/requests.log || true; }
before=$(asked 'IncludeItemTypes=Audio&StartIndex=0&Limit=200')
run "$task"
check "nothing changed, so the books are not read again" "$(($(asked 'IncludeItemTypes=Audio&StartIndex=0&Limit=200') - before))" 0

# The one-file book gets a second part, the named one loses one of its two, a chapter is renamed and a book is new.
change '(.items[] | select(.Id == "r1") | .Id = "z1" | .Name = "New Book") as $new
    | (.items[] | select(.Id == "p1") | .Id = "p2" | .Name = "Epilogue" | .IndexNumber = 9) as $epilogue
    | .items |= map(select(.Id != "n2") | if .Id == "q3" then .Name = "Chapter 3b" | .Changed = true else . end) + [$new, $epilogue]'
run "$task"
check "a new book appears without a library scan" "$(book 'New Book' .Type)" AudioBook
check "a renamed part changes" "$(parts)" '"Chapter 2","Chapter 3b","Chapter 4"'
check "what was heard stays heard" "$(position "$part")" '[0,true]'
check "a book that gained a part becomes a folder" "$(in_library Audiobooks | jq -c --arg name "$one" '[.Items[] | select(.Name == $name) | .Type]')" '["Folder"]'
check "with both parts" "$(files 'Audiobooks/Catch*' | wc -l)" 2

change '.items |= map(select(.Id != "z1" and .Id != "w2"))'
api POST /EmbyBridge/Sync '{"Full":true}' >/dev/null; wait_for "$task"
check "books gone from Emby are removed" "$(in_library Audiobooks | jq -c '[.Items[] | select(.Name == "New Book" or .Name == "Twin") | .Name]')" '["Twin"]'
check "with their folders" "$(docker exec "$id" ls $sync/Audiobooks | grep -c 'New Book\|Twin')" 1
check "a book that lost a part becomes a single one" "$(in_library Audiobooks | jq -c '[.Items[] | select(.Name == "Named") | .Type]')" '["AudioBook"]'

docker restart "$id" >/dev/null; base=http://$(docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' "$id"):8096
ready /System/Info/Public '{"LocalAddress'
run "$scan"
check "a restart and a full scan change nothing" "$(kinds Films) $(kinds TV) $(kinds Audiobooks)" '["Movie 1"] ["Episode 1","Season 1","Series 1"] ["AudioBook 17","Folder 2"]'
get "/Audio/$part/stream?static=true&mediaSourceId=$part" -o "$work/out"
check "and a part still plays" "$(same one.mp3 2>&1)" same
for kind in "Films Movie" "TV Episode"; do
    read -r name type <<<"$kind"
    video=$(in_library "$name" "&includeItemTypes=$type" | jq -r '.Items[0].Id')
    info "$video" >/dev/null; get "/Videos/$video/stream?static=true&mediaSourceId=$video" -o "$work/out"
    check "$name still play" "$(same film.mp4 2>&1)" same
done
echo "all passed${KEEP:+ $base}"
