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
   - Audiobooks: a folder per book in `Audiobooks`, see [below](#audiobooks).
3. **Range-aware playback relay** — `GET /EmbyBridge/Stream/{itemId}`, item-type
   agnostic (movies + episodes), signed links, expired Emby logins renewed during playback. ✅ built; upstream returns HTTP 206 for ranged requests

See [`docs/PLAN.md`](docs/PLAN.md) for the full scope, architecture, auth flow,
gotchas and the v2 roadmap.

## Install

In Jellyfin 12.4, open **Dashboard → Plugins → Manage repositories**, add

```
https://raw.githubusercontent.com/Stayingfalse/jellyfin-plugin-embybridge/claude/jellyfin-12.4/releases/manifest.json
```

then install **Emby Bridge** from the catalogue and restart Jellyfin. New versions are installed
by Jellyfin's own plugin update task and take effect at the next restart.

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
sync runs daily, or with **Sync now** on that page.

Then add Jellyfin libraries for what you sync: a *Movies* library on the `Movies` subfolder of the
sync directory and a *Shows* library on its `Shows` subfolder.

### Audiobooks

Emby libraries of the types *Audiobooks* and *Books* go to the `Audiobooks` subfolder, apart from films
and series. Add a Jellyfin library of the type **Books** on it. Only audiobooks are bridged, not e-books.

- A book in one file is one item, with its chapters where Emby knows them.
- A book in parts is a folder with the parts in listening order. Each part keeps its own position.
- Title, authors, narrators, year, genres, description and cover come from Emby.
- When Emby cannot play a book, playback just fails: the message videos below are for video only.

### Large libraries

A sync writes links and metadata for everything first, then fetches artwork as screen-sized
copies, a few at a time. Titles can be played as soon as Jellyfin has scanned them, before
their artwork arrives. An interrupted sync carries on where it left off.

After that, a sync fetches only what changed on Emby and updates just those titles in Jellyfin,
which takes seconds. Library scans are then only needed for your other libraries, so an hourly
scan can be set to daily or weekly. About once a week the sync compares everything, which also:

- removes titles that are gone from Emby. Each one is looked up on Emby first, and if more than
  25 files and a tenth of the library would go at once, they are kept until you confirm on the
  plugin page;
- finds anything Emby's list of changes missed. A sync also checks this itself by comparing the
  number of titles, and checks everything if they do not add up.

A renamed title is moved, with its watched status. Titles from a library you deselect are kept.
The plugin page shows the last sync and has buttons to start one or to check everything.

Series and episode details come from Emby too, so both libraries can have internet metadata
providers switched off, which keeps scans of large libraries fast. Leave chapter image and
trickplay extraction off: they would read every video from Emby.

### Starting quickly

Jellyfin inspects a `.strm` video over the network every time it is played. For bridged
titles the plugin supplies the file details from Emby instead, with one small request.
Titles whose details are incomplete or ambiguous (Dolby Vision, several versions, gaps in
the stream list) are still inspected.

- **Skip Intro:** intros and credits that Emby marked show up as Jellyfin media segments, so
  apps that support them can offer to skip. They are looked up when a title is played.
- **Subtitles:** text subtitles come from Emby as separate files, so Jellyfin does not have
  to read the whole video first. Picture-based ones (PGS, VobSub) still need that.
- **Converting:** Jellyfin reads the video through its own internal address rather than the
  public one, when the server answers on `127.0.0.1`.
- **Sound:** an AAC or Dolby Digital track is preferred over a DTS or TrueHD one in the same
  language. A track picked in the player always wins.

The file details and sound preference can be switched off on the plugin's page.

### When Emby is unavailable

Pressing play first asks Emby about the title. If it cannot play, Jellyfin shows a short
message as a video, so every app can display it:

- **Emby isn't responding**, after about 6 seconds of trying
- **Emby Bridge needs signing in**, when the sign-in is refused or was removed
- **No longer available**, when the title is gone from Emby

Watching the message does not change the title's watched status or resume position. The
next press of play tries Emby again.

If the connection drops during playback, the relay reconnects for up to a minute and carries
on from the same byte. Short dropouts are hidden by the player's buffer.

### Stream links

Each `.strm` link carries a signature, so an item cannot be streamed by guessing its id.
Treat the files as private: anyone who has a complete link can play that item. Signing out
makes all existing links stop working; the next sync writes new ones.

Upgrading from 1.0: older links have no signature and stop working. Run the sync, point
your libraries at the two subfolders, then delete the old folders directly under the sync
directory.

## Licence

TBD.
