# jellyfin-plugin-embybridge

**Emby Bridge** — a **playback-only** Jellyfin plugin that surfaces a remote
[Emby](https://emby.media) server's library inside Jellyfin and relays playback
on demand.

It writes only a catalogue (`.strm` pointers, `.nfo` metadata and artwork) so the
titles appear in Jellyfin, and proxies the playback stream through Jellyfin when you
press play. **It does not download, cache or persist media files** — it uses the
remote account's existing playback access and nothing more.

## Status

Early development. v1 feature-complete and validated end to end against a live
Emby Connect account. Loads, signs in, syncs and plays inside Jellyfin 12.4.0 (tested
against a mock Emby server, not yet with a live account on 12.4).

1. **Auth** — Emby Connect sign-in (PIN + username/password fallback) and the
   per-server token exchange. ✅ built + validated live
2. **Library-filtered sync task** — incremental, paced:
   - Movies: folder-per-movie `.strm` + `movie.nfo` (IMDb/TMDb/TVDb ids) + artwork.
   - TV (lean): `Series (Year)/tvshow.nfo` + `Season NN/… SxxEyy.strm`; no per-episode
     `.nfo`/artwork — Jellyfin scrapes detail from the series ids. Scales to ~200k+
     episodes. ✅ built + endpoints/layout validated live
3. **Range-aware playback relay** — `GET /EmbyBridge/Stream/{itemId}`, item-type
   agnostic (movies + episodes). ✅ built; upstream returns HTTP 206 for ranged requests

See [`docs/PLAN.md`](docs/PLAN.md) for the full scope, architecture, auth flow,
gotchas and the v2 roadmap.

## Build

Requires the .NET 10 SDK and a `Jellyfin.Controller` version matching your server
(12.4.x).

```bash
dotnet publish Jellyfin.Plugin.EmbyBridge -c Release
```

The build output `Jellyfin.Plugin.EmbyBridge.dll` is the plugin.

## Deploy (dev)

Create `config/plugins/EmbyBridge/` in your Jellyfin server (in Docker, under the
mapped config volume) and copy **only** these two files into it:

- `Jellyfin.Plugin.EmbyBridge.dll` (from `dotnet publish`, ~88 KB)
- `meta.json` (in this repo root)

> **Do not** copy the rest of the `publish/` folder. It contains Jellyfin's own
> framework assemblies (`MediaBrowser.*`, `Jellyfin.*`, `Microsoft.Extensions.*`)
> which the server already provides — shipping them causes assembly-load conflicts.

Restart Jellyfin. The plugin appears under **Dashboard → Plugins → Emby Bridge**;
its config page drives Emby Connect sign-in, server + library selection, and the
sync runs from **Dashboard → Scheduled Tasks → "Emby Bridge: Sync libraries"**.

## Licence

TBD.
