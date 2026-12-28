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
Emby Connect account; not yet exercised inside a running Jellyfin.

1. **Auth** — Emby Connect sign-in (PIN + username/password fallback) and the
   per-server token exchange. ✅ built + validated live
2. **Library-filtered sync task** — `.strm` + `.nfo` (with IMDb/TMDb/TVDb ids) +
   artwork, folder-per-movie, incremental. ✅ built + endpoints validated live
3. **Range-aware playback relay** — `GET /EmbyBridge/Stream/{itemId}`. ✅ built;
   upstream returns HTTP 206 for ranged requests

See [`docs/PLAN.md`](docs/PLAN.md) for the full scope, architecture, auth flow,
gotchas and the v2 roadmap.

## Build

Requires the .NET 8 SDK and a `Jellyfin.Controller` version matching your server
(10.10.x).

```bash
dotnet publish Jellyfin.Plugin.EmbyBridge -c Release
```

The build output `Jellyfin.Plugin.EmbyBridge.dll` is the plugin.

## Deploy (dev)

Copy the built `.dll` into your Jellyfin server's plugins folder
(`config/plugins/EmbyBridge/`; in Docker, the mapped plugins volume) and restart
Jellyfin. The plugin then appears under **Dashboard → Plugins → Emby Bridge**.

## Licence

TBD.
