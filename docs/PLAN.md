# Emby Bridge — Jellyfin Plugin: Plan

A **playback-only** Jellyfin plugin that surfaces a remote **Emby** server's library
inside Jellyfin and relays playback on demand. It does **not** download, cache, or
persist media files. It writes only a catalogue (`.strm` pointers + `.nfo` metadata +
artwork) so the titles appear in Jellyfin, and proxies the playback stream through
Jellyfin when you press play.

> Scope boundary: this plugin uses the access the Emby account already has — playback.
> It deliberately does **not** persist media, and is not a download/sync-to-disk tool.

## How it fits the wider setup

This plugin is one of two independent sources feeding a single Jellyfin instance:

- **Acquired content** (handled in a separate workstream): `get-iplayer` + an
  `rsync` bridge to iDrive e2, landing real media files in Jellyfin's own libraries.
- **Emby Bridge** (this repo): a separate, playback-only window onto an existing
  Emby server. No media written locally.

Build here → hand the compiled plugin to the deploy workstream to install alongside
everything else.

## v1 scope (bare essentials)

1. **Emby Connect authentication** via a dashboard config page:
   - **PIN flow** (TV-style `emby.media/pin` sign-in) — primary.
   - **Username/password fallback** (`POST https://connect.emby.media/service/user/authenticate`)
     — documented, used as the known-good reference while the PIN shapes are confirmed.
   - List linked servers (`GET https://connect.emby.media/service/servers?userId={ConnectUserId}`),
     pick one, persist its `Url` + `AccessKey`.
   - Exchange the Connect `AccessKey` for a local server session
     (`GET {ServerUrl}/Connect/Exchange?format=json&ConnectUserId={ConnectUserId}`)
     to obtain `LocalUserId` + `AccessToken`.
2. **Library-filtered sync** (`IScheduledTask`, manual + scheduled):
   - Config page lists the remote libraries (`GET Users/{id}/Views`); user ticks which to bridge.
   - Page through `Users/{LocalUserId}/Items?Recursive=true&IncludeItemTypes=Movie&ParentId=…`
     with `Fields=Overview,Genres,ProductionYear,ProviderIds,CommunityRating,OfficialRating,RunTimeTicks`.
   - Write **folder-per-movie**: `.strm` + `movie.nfo` (incl. IMDb/TMDb IDs) + `poster.jpg` + `fanart.jpg`.
3. **Stream relay** (`ApiController`):
   - `GET /EmbyBridge/Stream/{itemId}` → relays `{ServerUrl}/emby/Videos/{itemId}/stream?Static=true`
     with `X-Emby-Token`, forwarding `Range` and streaming to `Response.Body` (seeking works).

**Filtering decision:** filter by **library** (whole-library selection). Metadata/artwork
(`.nfo` + images) **pulled forward from v2** so a larger set identifies cleanly.

### TV support (lean) — added after v1
- Library picker also offers `tvshows`-type libraries; the sync dispatches by
  `CollectionType`.
- **Two-pass walk per TV library:** pass 1 enumerates `Series` and writes one
  `tvshow.nfo` (title, year, IMDb/TMDb/TVDb `uniqueid`s) per series; pass 2
  enumerates `Episode` recursively and writes `Series (Year)/Season NN/Series (Year)
  SxxEyy.strm` (season = `ParentIndexNumber`, episode = `IndexNumber`).
- **Lean by design:** no per-episode `.nfo`, no artwork pulled from Emby. Jellyfin
  scrapes series art + episode titles/plots/thumbnails from the provider ids. This is
  the only sane choice at ~221k episodes: ~243k light files, zero image pulls, instead
  of ~720k files + 221k image downloads hammering the source.
- **Paced + incremental:** listing is one request at a time (200 items) with a short delay
  and retries. Links and metadata for all libraries come first; artwork follows, resized by
  the server, 4 downloads at a time. Files that exist are kept, so re-runs only add.
- Episodes stream through the same relay (`/Videos/{id}/stream?Static=true`), verified
  to return HTTP 206 for an episode item — no relay changes needed.
- **Caveat to keep in mind:** bridging a ~221k-episode library means Jellyfin itself
  hosts a ~221k-item library; its own scans/backups get heavy. Scope by library.

### Explicitly out of scope (for now)
- Stale-file cleanup / delta reconciliation (adds + skips-existing only)
- Multi-server management
- Installable-repo packaging (dev = copy the built `.dll` in)

## Architecture

```
┌──────────────┐   PIN / pwd auth    ┌────────────────────┐
│ config page  │────────────────────▶│ connect.emby.media │
│ (dashboard)  │   list servers      └────────────────────┘
└──────┬───────┘
       │ calls our own controller (server-side, avoids CORS/custom headers in browser)
       ▼
┌──────────────────────────────────────────────────────────┐
│ EmbyBridgeController (ASP.NET)                             │
│  • auth/password, auth/pin/start, auth/pin/poll            │
│  • servers, select-server (→ Connect/Exchange)             │
│  • libraries                                               │
│  • Stream/{itemId}  ← playback relay (Range-aware)         │
└──────┬───────────────────────────────────────────────────┘
       │ exchanged AccessToken (X-Emby-Token)
       ▼
┌────────────────────┐    on-demand playback bytes    ┌──────────┐
│ remote Emby server │───────────────────────────────▶│ Jellyfin │
└────────────────────┘                                 │ player   │
         ▲  sync task writes .strm/.nfo/art            └──────────┘
         └──────────────────────────────────────────────┘
```

## Project structure

```
Jellyfin.Plugin.EmbyBridge/
├── Plugin.cs                       # BasePlugin<PluginConfiguration>, IHasWebPages
├── PluginServiceRegistrator.cs     # DI: HttpClient + ConnectClient
├── Configuration/
│   ├── PluginConfiguration.cs
│   └── configPage.html
├── EmbyConnect/
│   ├── ConnectClient.cs            # auth (pwd + pin), servers, exchange
│   └── Models/                     # Connect* / Exchange* / Pin* DTOs
├── Playback/                       # file details, subtitles, message videos, stream relay
├── Api/
│   └── EmbyBridgeController.cs      # config-page actions (+ Stream relay, later)
├── ScheduledTasks/
│   └── LibrarySyncTask.cs           # writes the catalogue, removes what is gone
└── Sync/                           # state between runs, updates of single titles in Jellyfin
build.yaml                          # plugin manifest (targetAbi)
```

## Auth flow detail

### Username/password (fallback, documented)
1. `POST https://connect.emby.media/service/user/authenticate`
   headers: `X-Application: JellyfinBridge/1.0.0`, `Content-Type: application/json`
   body: `{ "nameOrEmail": "...", "rawpw": "..." }`
   → `ConnectAccessToken` (a.k.a. `AccessToken`) + `ConnectUserId` (a.k.a. `User.Id`).
2. `GET https://connect.emby.media/service/servers?userId={ConnectUserId}`
   headers: `X-Application`, `X-Connect-UserToken: {ConnectAccessToken}`
   → servers, each with `Url` / `LocalAddress` / `RemoteAddress` + `AccessKey`.
3. `GET {ServerUrl}/Connect/Exchange?format=json&ConnectUserId={ConnectUserId}`
   headers: `X-Emby-Token: {AccessKey}`,
   `X-Emby-Authorization: MediaBrowser Client="JellyfinBridge", Device="Jellyfin", DeviceId="{deviceId}", Version="1.0.0"`
   → `LocalUserId` + `AccessToken` (local, per-server, used for everything after).

### PIN (primary) — shapes confirmed against the live API 2026-12
Probed `connect.emby.media` directly (no credentials needed for create/poll):
Send `Content-Type: application/json` with no `charset`: with one, Connect answers 400
(seen live 2026-12-28).

1. `POST https://connect.emby.media/service/pin` — create: body `{ deviceId, appName }`
   → `{ "Id": null, "Pin": "49317", "DeviceId": "...", "IsExpired": false,
       "IsConfirmed": false, "AccessToken": null }`. **Verified.**
2. Show `Pin`; user confirms at `https://emby.media/pin`.
3. Poll `GET https://connect.emby.media/service/pin?deviceId={DeviceId}&pin={Pin}`
   → same object; `AccessToken` is `"none"` until confirmed. **Verified.**
4. When confirmed, the poll response's `AccessToken` is populated (32-char token).
   To also get the user id: `POST https://connect.emby.media/service/pin/authenticate`
   body `{ deviceId, pin }` → **`{ "UserId": "302673", "AccessToken": "<32 chars>" }`**. **Verified with a real confirmed PIN.**
   - The user id field is **`UserId`** (not `ConnectUserId`, not `User.Id`).
   - `/service/pin/exchange` **does not exist (404)**.
   - **A PIN is single-use/short-lived:** after `authenticate`, polling it returns 404.
     So: poll until `IsConfirmed`, then `authenticate` exactly once.

This closes the PIN unknowns. `ConnectAuthResult` resolves the id from `UserId`,
`ConnectUserId`, or `User.Id` (in that order) and the token from `AccessToken` or
`ConnectAccessToken`, so the password path (which uses the other shapes) still works.
`GET /service/user` with the token also exists (401 without one) as a fallback.

### Full chain validated live 2026-12 (real confirmed PIN, one account)
All four steps returned HTTP 200 and matched the models:
- `POST /pin/authenticate` → `{ UserId, AccessToken }`.
- `GET /service/servers?userId=` → **bare JSON array** of
  `{ Id, Url, Name, SystemId, AccessKey, LocalAddress, UserType, SupporterKey }`.
  **Note:** servers expose `Url` (WAN https) + `LocalAddress`; there is **no
  `RemoteAddress`** field. `ConnectServer.ResolveUrl(preferRemote:true)` already
  falls back `RemoteAddress → Url → LocalAddress`, so it correctly picks the https `Url`.
- `GET {server}/Connect/Exchange?format=json&ConnectUserId=` with `X-Emby-Token: {AccessKey}`
  → `{ LocalUserId, AccessToken }` exactly.
- `GET {server}/emby/Users/{LocalUserId}/Views` → libraries, each with `Id` (numeric
  string, used as `ParentId`), `Name`, and `CollectionType` (movies / tvshows /
  audiobooks / …). v1 library picker can default to `CollectionType == "movies"`.

Full v1 pipeline validated live 2026-12 (same account):
- `Users/{id}/Items` movie page returns `ProviderIds` populated with `Imdb`, `Tmdb`
  **and** `Tvdb` → `.nfo` matching is reliable.
- Artwork `Items/{id}/Images/Primary` and `Items/{id}/Images/Backdrop/0` both return
  `200 image/jpeg`.
- `Range: bytes=0-1` to `Videos/{id}/stream?Static=true` returns `206` with
  `Content-Range` + `Accept-Ranges: bytes` → relay seeking works.
- Movies-type library counts observed (one account): ~12.4k movies total, dominated
  by one ~11.6k library — comfortably handled by library filtering, not the 100k+
  originally feared (that count was TV episodes, out of v1 scope).

## Gotchas (track as we go)

- **PIN endpoints** — create/poll shapes confirmed live (see auth flow above);
  token path is `/pin/authenticate` (not `/pin/exchange`, which 404s). The only piece
  left to observe is the confirmed-PIN response body; `ConnectClient` logs raw PIN
  responses at debug so that one observation closes it.
- **`X-Emby-Authorization` format is strict** — `MediaBrowser Client="…", Device="…",
  DeviceId="…", Version="…"`; malformed → opaque 401. Use one **persisted `DeviceId`**.
- **`AccessKey` is per-server** (from the `/service/servers` entry), not the Connect token.
- **Tokens expire** → persist `AccessKey` + `ConnectUserId`, **re-exchange on 401**.
- **Local vs. remote URL** — `/service/servers` returns both; pick deliberately (likely remote).
- **Cross-origin:** all `connect.emby.media` calls happen **server-side** in our controller,
  not from the config page's browser JS.
- **Jellyfin ABI / framework:** target `net10.0`, `Jellyfin.Controller` matching the server
  (12.4.x), `build.yaml` `targetAbi` aligned, or the plugin won't load.
- **Relay auth:** Jellyfin's player fetches the `.strm` URL, so the route is
  `[AllowAnonymous]` and each link carries an HMAC of its item id (`StreamLink`).
- **`.nfo` matching:** rely on **ProviderIds** (IMDb/TMDb) for exact identification;
  set the Jellyfin library to **prefer local metadata/images** so it doesn't re-scrape.
- **Secrets at rest:** Jellyfin stores plugin config as **plaintext XML** (no secret vault).
  Don't claim encryption; lock down `config/plugins/configurations/` file perms.
- **Relay streaming:** `HttpCompletionOption.ResponseHeadersRead` + copy to `Response.Body`;
  forward `Range`, copy `206`/`Content-Range`/`Content-Length`/`Accept-Ranges`/`Content-Type`.

- **Playback wrappers (1.3):** `PluginServiceRegistrator` replaces Jellyfin's `IMediaSourceManager`,
  `ISubtitleEncoder` and `IUserDataManager` with wrappers around the originals. A Jellyfin update that changes one of these
  interfaces needs a rebuild. They act only on items whose `.strm` holds a validly signed link.
- **Message videos (1.3):** `Playback/Notices/*.mp4.br` are four-hour stills (`docs/make-notices.py`: one encoded minute,
  repeated, Brotli-packed). The length makes resuming partway work and stops autoplay from moving
  on. They are served under the title's own source id because players ask for the id they know;
  `BridgeUserDataManager` discards progress reports while one is showing.
- **Stream positions matter:** ffmpeg selects streams by position, so Emby's list is used only when
  it is gapless and there is a single version. Otherwise Jellyfin inspects the file (`StreamMapper`).

- **Changes only (1.4):** `MinDateLastSaved` selects them. It is not trusted: each library's growth
  must be covered by listed items that had no file, or the run turns into a full one. Per Emby id,
  `{data}/embybridge/files.json.gz` holds the file, which is how renames are recognised.
- **Single-title updates (1.4):** `LibraryUpdater` does for one title what `Folder` does for each new
  child in a scan. `ILibraryMonitor` is unsuitable: changes to neighbouring folders become a refresh
  of their parent, the whole library. Removals go first so that the new title inherits watched status.
  More than 1000 titles, or a run that was killed, leads to a normal library scan.

- **Audiobooks (1.6):** Emby lists them like music: `Audio` items with an `AlbumId`. Jellyfin 12.4 follows
  `.strm` links for videos only and hides some books in parts, so `Books/BookResolver` recognises the
  folders, `BookLinkProvider` restores the link (Jellyfin does not store it for audiobooks), `BookDetailsProvider` supplies the metadata (Jellyfin reads no `.nfo` for audiobooks) and
  `BridgeMediaSourceManager` swaps in the link for the server's own requests. Links carry `&type=audio`,
  because Emby serves sound from `/Audio/{id}/stream`. A changed book library is read whole, since one new
  file can turn a single-file book into one in parts. Tested against a mock Emby only.
- **Tests:** `tests/run.sh` runs the built plugin in the real Jellyfin image against `tests/emby.py`, a mock.

## v2 roadmap (still playback-only)

- Not wanted: copying or syncing watch history from Emby. Watched status lives in Jellyfin only.
- Richer metadata/artwork edge cases; items lacking ProviderIds; optional per-episode
  `.nfo`/thumbnails for smaller TV libraries.
- Hardened auth: auto re-exchange, clear "reconnect" state on config page, backoff.
- Multi-server selection + per-server libraries.
- Picture-based subtitles (PGS) without reading the whole video.

## Build & deploy handoff
- Release: raise the version, run `docs/package.sh "What changed"`, commit and push `releases/`.
  Jellyfin reads the manifest from this branch; keep the branch, or move the address with it
  (README, `docs/package.sh`, and the repository setting of each server).
- Build: `dotnet publish -c Release` → `Jellyfin.Plugin.EmbyBridge.dll` (the deliverable).
- Deploy (other workstream): drop the `.dll` (+ `meta.json`) into Jellyfin's
  `config/plugins/EmbyBridge/` (Docker: the mapped plugins volume), restart Jellyfin.
- Then: add the `Movies` subfolder of the sync directory as a **Movies** library and `Shows` as a **Shows** library, set to prefer local metadata,
  sign in on the plugin config page, pick libraries, run the sync task.
