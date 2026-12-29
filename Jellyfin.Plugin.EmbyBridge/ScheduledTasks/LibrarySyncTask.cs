using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.EmbyBridge.Books;
using Jellyfin.Plugin.EmbyBridge.Configuration;
using Jellyfin.Plugin.EmbyBridge.EmbyConnect;
using Jellyfin.Plugin.EmbyBridge.EmbyConnect.Models;
using Jellyfin.Plugin.EmbyBridge.Sync;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EmbyBridge.ScheduledTasks;

/// <summary>
/// Writes a playback-only catalogue for the selected remote Emby libraries.
/// Movies: folder-per-movie (.strm + movie.nfo + artwork). TV: series folders with a
/// tvshow.nfo (provider ids) and SxxEyy .strm files per episode — lean, no per-episode
/// artwork. Most runs fetch only what changed on Emby; about once a week everything is
/// compared, which also removes what is gone. No media is downloaded. Movies, TV and audiobooks go to
/// separate subfolders, because a Jellyfin library only recognises one of them. Links and metadata for everything are
/// written first, so all titles are playable early; artwork, the slow part, follows.
/// </summary>
public class LibrarySyncTask : IScheduledTask
{
    /// <summary>The subfolder of the sync directory that holds movies.</summary>
    public const string MoviesFolder = "Movies";

    /// <summary>The subfolder of the sync directory that holds TV series.</summary>
    public const string ShowsFolder = "Shows";

    /// <summary>The subfolder of the sync directory that holds audiobooks.</summary>
    public const string BooksFolder = "Audiobooks";

    private const string AudioType = "Audio";

    private const int PageSize = 200;
    private const int PageDelayMs = 150; // gentle pacing between pages
    private const int PageAttempts = 4;
    private const int ArtworkDownloads = 4; // at the same time
    private const int ArtworkFailureLimit = 40; // in a row

    // Screen-sized copies: the originals can be several MB each.
    private const string PosterQuery = "Images/Primary?maxWidth=500&quality=85&format=jpg";
    private const string FanartQuery = "Images/Backdrop/0?maxWidth=1280&quality=80&format=jpg";

    private const string EpisodeFields = "Overview,PremiereDate";

    // Raise when the files are written differently, so that the next sync checks them all.
    private const string FilesVersion = "1";

    private const int IdBatch = 100;
    private const int NamesShown = 12;

    // More vanished files than this, and than a tenth of the library, need a confirmation.
    private const int RemovalFloor = 25;
    private const int RemovalShare = 10;

    // Every so often everything is compared: that finds removals, and anything missed.
    private static readonly TimeSpan FullCheckInterval = TimeSpan.FromDays(6.5);

    // Fetched again each time, in case the clocks differ or Emby saves late.
    private static readonly TimeSpan Overlap = TimeSpan.FromDays(1);

    private static readonly HashSet<string> OwnFiles =
        new(StringComparer.Ordinal) { "movie.nfo", "tvshow.nfo", "poster.jpg", "fanart.jpg", BookFolder.BookFile };

    private const string MetadataFields =
        "Overview,Genres,ProductionYear,ProviderIds,CommunityRating,OfficialRating,RunTimeTicks";

    private readonly ConnectClient _connect;
    private readonly EmbySession _session;
    private readonly SyncStore _store;
    private readonly LibraryUpdater _updater;
    private readonly ILogger<LibrarySyncTask> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibrarySyncTask"/> class.
    /// </summary>
    /// <param name="connect">The Emby Connect client.</param>
    /// <param name="session">Renews the Emby session when its token is rejected.</param>
    /// <param name="store">Keeps what is remembered between runs.</param>
    /// <param name="updater">Tells Jellyfin about changed titles.</param>
    /// <param name="logger">The logger.</param>
    public LibrarySyncTask(
        ConnectClient connect, EmbySession session, SyncStore store, LibraryUpdater updater, ILogger<LibrarySyncTask> logger)
    {
        _store = store;
        _updater = updater;
        _connect = connect;
        _session = session;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Emby Bridge: Sync libraries";

    /// <inheritdoc />
    public string Key => "EmbyBridgeLibrarySync";

    /// <inheritdoc />
    public string Description => "Writes .strm/.nfo for the selected remote Emby libraries (playback-only; no media is downloaded).";

    /// <inheritdoc />
    public string Category => "Emby Bridge";

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(3).Ticks
        };
    }

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var request = _store.TakeRequest();
        var c = Plugin.Instance!.Configuration;
        var problem = !c.IsServerLinked ? "no server linked"
            : string.IsNullOrWhiteSpace(c.SyncDirectory) ? "no sync directory configured"
            : c.SelectedLibraryIds is null || c.SelectedLibraryIds.Length == 0 ? "no libraries selected"
            : null;
        if (problem is not null)
        {
            _logger.LogWarning("Emby Bridge: {Problem}; skipping sync.", problem);
            return;
        }

        Directory.CreateDirectory(c.SyncDirectory);
        var baseUrl = string.IsNullOrWhiteSpace(c.StreamBaseUrl)
            ? "http://localhost:8096"
            : c.StreamBaseUrl.TrimEnd('/');

        var state = _store.Load();
        var interrupted = state.InProgress;
        var fingerprint = Fingerprint(c, baseUrl);
        var run = new SyncRun(c, baseUrl, progress) { Full = request.Full || request.AllowRemovals, Files = _store.LoadFiles() };
        if (state.SyncedUpTo is null
            || state.LastFullCheck is null
            || run.Report.Started - state.LastFullCheck > FullCheckInterval
            || run.Files.Count == 0
            || state.Fingerprint != fingerprint)
        {
            run.Full = true;
        }

        state.InProgress = true;
        _store.Save(state);
        using var hold = _updater.HoldMonitor(c.SyncDirectory);
        try
        {
            var counts = await SyncCatalogueAsync(run, state, cancellationToken).ConfigureAwait(false);
            if (run.Full)
            {
                await RemoveVanishedAsync(run, request.AllowRemovals, cancellationToken).ConfigureAwait(false);
            }

            if (run.Full && run.Complete)
            {
                foreach (var id in run.Files.Keys.Where(x => !run.ClaimedIds.Contains(x)).ToList())
                {
                    run.Files.Remove(id);
                }
            }

            _logger.LogInformation(
                "Emby Bridge: links and metadata done ({Kind}): {Added} added, {Updated} updated, {Removed} removed, {Processed} processed. {Artwork} images to fetch.",
                run.Full ? "everything" : "changes", run.Report.Added, run.Report.Updated, run.Report.Removed, run.Processed, run.Artwork.Count);

            var gaveUp = await FetchArtworkAsync(run, cancellationToken).ConfigureAwait(false);

            _store.SaveFiles(run.Files);

            // Only now: a run that stops earlier leaves the same changes for the next one.
            state.SyncedUpTo = run.Report.Started;
            state.Counts = counts;
            state.Fingerprint = fingerprint;
            state.LastFullCheck = gaveUp || !run.Complete ? null : run.Full ? run.Report.Started : state.LastFullCheck;
            run.Report.Succeeded = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            run.Report.Message = "Stopped before it finished. The next sync carries on.";
            throw;
        }
        catch (Exception ex)
        {
            run.Report.Message = $"Stopped by an error: {ex.Message}";
            throw;
        }
        finally
        {
            state.PendingTitles = state.PendingTitles.Union(run.Changed, StringComparer.Ordinal).ToList();
            state.InProgress = interrupted; // the next run still has to make up for the lost list
            Finish(run, state);
        }

        await _updater.ApplyAsync(c.SyncDirectory, state.PendingTitles, interrupted, cancellationToken).ConfigureAwait(false);
        state.InProgress = false;
        Finish(run, state);
        progress.Report(100);
        _logger.LogInformation(
            "Emby Bridge sync complete: {Added} added, {Updated} updated, {Removed} removed, {Failed} failed, {Fetched} images fetched.",
            run.Report.Added, run.Report.Updated, run.Report.Removed, run.Report.Failed, run.Report.Images);
    }

    private void Finish(SyncRun run, SyncState state)
    {
        run.Report.Finished = DateTime.UtcNow;
        run.Report.Full = run.Full;
        state.LastRun = run.Report;
        _store.Save(state);
    }

    /// <summary>A change to any of these means the files on disk no longer match.</summary>
    private static string Fingerprint(PluginConfiguration c, string baseUrl)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(
            '\n', FilesVersion, StreamLink.Build(baseUrl, string.Empty), c.ServerSystemId, c.SyncDirectory, string.Join(',', c.SelectedLibraryIds.Order())))));

    /// <summary>Writes links and metadata for everything, or for what changed since the last run.</summary>
    /// <returns>How many items Emby has now.</returns>
    private async Task<Dictionary<string, int>> SyncCatalogueAsync(SyncRun run, SyncState state, CancellationToken ct)
    {
        var views = await GetViewsWithReauth(run.Config, ct).ConfigureAwait(false);
        var libraries = new List<(string Id, string Type)>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var lib in run.Config.SelectedLibraryIds)
        {
            var view = views.FirstOrDefault(v => string.Equals(v.Id, lib, StringComparison.OrdinalIgnoreCase));
            string[] types = view?.CollectionType?.ToLowerInvariant() switch
            {
                "tvshows" => ["Series", "Episode"],
                "audiobooks" or "books" => [AudioType],
                _ => ["Movie"]
            };
            foreach (var type in types)
            {
                var key = lib + "|" + type;
                counts[key] = await CountAsync(run.Config, lib, type, ct).ConfigureAwait(false);
                libraries.Add((lib, type));
                _logger.LogInformation(
                    "Emby Bridge: library {Name} has {Count} items of type {Type}.", view?.Name ?? lib, counts[key], type);
                if (!run.Full && !state.Counts.ContainsKey(key))
                {
                    run.Full = true;
                }
            }
        }

        if (!run.Full)
        {
            var since = (state.SyncedUpTo!.Value - Overlap).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            var filter = "MinDateLastSaved=" + Uri.EscapeDataString(since);
            foreach (var (lib, type) in libraries)
            {
                if (type == AudioType)
                {
                    // Whether a book is in parts shows only in the whole list, which is short.
                    var changed = await FetchPageAsync<CountProbe>(run.Config, lib, type, string.Empty, filter, 0, 0, ct).ConfigureAwait(false);
                    if (changed.TotalRecordCount > 0 || counts[lib + "|" + type] != state.Counts[lib + "|" + type])
                    {
                        await SyncBooksAsync(run, lib, ct).ConfigureAwait(false);
                    }

                    continue;
                }

                await SyncTypeAsync(run, lib, type, filter, ct).ConfigureAwait(false);
                await AddNewSeriesEpisodesAsync(run, ct).ConfigureAwait(false);
            }

            // The libraries grew by more than Emby listed: do not trust the list.
            foreach (var type in libraries.Where(x => x.Type != AudioType).GroupBy(x => x.Type))
            {
                var missed = type.Sum(x => counts[x.Id + "|" + x.Type] - state.Counts[x.Id + "|" + x.Type]) - run.UnfamiliarCount(type.Key);
                if (missed > 0)
                {
                    _logger.LogInformation(
                        "Emby Bridge: {Missed} new items of type {Type} were not in Emby's list of changes; checking everything.", missed, type.Key);
                    run.Full = true;
                }
            }

            if (!run.Full)
            {
                await SettleContestedAsync(run, ct).ConfigureAwait(false);
                return counts;
            }

            run.StartOver();
        }

        run.Total = counts.Values.Sum(x => (long)x);
        foreach (var (lib, type) in libraries)
        {
            await SyncTypeAsync(run, lib, type, string.Empty, ct).ConfigureAwait(false);
        }

        return counts;
    }

    private Task SyncTypeAsync(SyncRun run, string lib, string type, string filter, CancellationToken ct) => type switch
    {
        AudioType => SyncBooksAsync(run, lib, ct),
        "Series" => ForEachItemAsync<SeriesItem>(
            run, lib, type, MetadataFields, filter, null, x => WriteSeriesAsync(run, x, ct), ct),
        "Episode" => ForEachItemAsync<EpisodeItem>(
            run, lib, type, EpisodeFields, filter, page => FindSeriesAsync(run, page, ct), x => WriteEpisodeAsync(run, x, ct), ct),
        _ => ForEachItemAsync<MovieItem>(
            run, lib, type, MetadataFields, filter, null, x => WriteMovieAsync(run, x, ct), ct)
    };

    /// <summary>
    /// Runs an action on every item of a type in a library, page by page. One bad item is
    /// logged and skipped.
    /// </summary>
    private async Task ForEachItemAsync<T>(
        SyncRun run, string lib, string type, string fields, string filter,
        Func<List<T>, Task>? prepare, Func<T, Task> write, CancellationToken ct)
    {
        var startIndex = 0;
        while (true)
        {
            var page = await FetchPageAsync<T>(run.Config, lib, type, fields, filter, startIndex, PageSize, ct).ConfigureAwait(false);
            if (startIndex == 0 && !run.Full)
            {
                run.Total += page.TotalRecordCount;
            }

            if (page.Items.Count == 0)
            {
                run.Complete &= startIndex >= page.TotalRecordCount;
                break;
            }

            if (prepare is not null)
            {
                await prepare(page.Items).ConfigureAwait(false);
            }

            foreach (var item in page.Items)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await write(item).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    run.Report.Failed++;
                    _logger.LogWarning(ex, "Emby Bridge: failed to write a {Type}", type);
                }

                run.Bump();
            }

            startIndex += page.Items.Count;
            if (startIndex >= page.TotalRecordCount)
            {
                break;
            }

            await Task.Delay(PageDelayMs, ct).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------- movies

    private static async Task WriteMovieAsync(SyncRun run, MovieItem movie, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(movie.Id) || string.IsNullOrWhiteSpace(movie.Name))
        {
            run.NoteUnfamiliar("Movie", movie.Id);
            return;
        }

        var folderName = FolderName(movie.Name!, movie.ProductionYear);
        var title = Path.Combine(MoviesFolder, folderName);
        var dir = Path.Combine(run.Config.SyncDirectory, title);
        var strmPath = Path.Combine(dir, folderName + ".strm");
        if (await WriteLinkAsync(run, "Movie", strmPath, movie.Id!, title, folderName, ct).ConfigureAwait(false))
        {
            await WriteNfoAsync(run, Path.Combine(dir, "movie.nfo"), BuildMovieNfo(movie), title, !run.Full, ct).ConfigureAwait(false);
            run.QueueArtwork(movie.Id!, title, movie.ImageTags, movie.BackdropImageTags);
        }
    }

    // ----------------------------------------------------------------------- tv

    private static async Task WriteSeriesAsync(SyncRun run, SeriesItem series, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(series.Id) || string.IsNullOrWhiteSpace(series.Name))
        {
            run.NoteUnfamiliar("Series", series.Id);
            return;
        }

        var folderName = FolderName(series.Name!, series.ProductionYear);
        var known = !run.SeriesFolders.TryAdd(series.Id!, folderName);
        var title = Path.Combine(ShowsFolder, folderName);
        var dir = Path.Combine(run.Config.SyncDirectory, title);
        var nfoPath = Path.Combine(dir, "tvshow.nfo");
        if (known)
        {
            return;
        }

        if (!run.Claimed.Add(nfoPath))
        {
            run.NoteUnfamiliar("Series", series.Id);
            return;
        }

        if (!Directory.Exists(dir))
        {
            run.NoteUnfamiliar("Series", series.Id);
            run.NewSeries.Add(series.Id!);
            Directory.CreateDirectory(dir);
        }

        // Files from before 1.2 hold ids only; replace those.
        var replace = !run.Full
            || (File.Exists(nfoPath)
                && !string.IsNullOrEmpty(series.Overview)
                && !(await File.ReadAllTextAsync(nfoPath, ct).ConfigureAwait(false)).Contains("<plot>", StringComparison.Ordinal));
        await WriteNfoAsync(run, nfoPath, BuildTvshowNfo(series), title, replace, ct).ConfigureAwait(false);
        run.QueueArtwork(series.Id!, title, series.ImageTags, series.BackdropImageTags);
    }

    /// <summary>Looks up the series of episodes whose series itself did not change.</summary>
    private async Task FindSeriesAsync(SyncRun run, List<EpisodeItem> episodes, CancellationToken ct)
    {
        var missing = episodes.Select(x => x.SeriesId).OfType<string>()
            .Where(x => x.Length > 0 && !run.SeriesFolders.ContainsKey(x)).Distinct(StringComparer.Ordinal).ToList();
        if (run.Full || missing.Count == 0)
        {
            return;
        }

        foreach (var series in await FetchByIdAsync<SeriesItem>(run.Config, "Series", MetadataFields, missing, ct).ConfigureAwait(false))
        {
            await WriteSeriesAsync(run, series, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Fetches all episodes of series whose folder is new. For one that was renamed on Emby,
    /// the episodes themselves need not have changed.
    /// </summary>
    private async Task AddNewSeriesEpisodesAsync(SyncRun run, CancellationToken ct)
    {
        while (run.NewSeries.Count > 0)
        {
            var id = run.NewSeries[^1];
            run.NewSeries.RemoveAt(run.NewSeries.Count - 1);
            await ForEachItemAsync<EpisodeItem>(
                run, id, "Episode", EpisodeFields, string.Empty, null, x => WriteEpisodeAsync(run, x, ct), ct).ConfigureAwait(false);
        }
    }

    private static async Task WriteEpisodeAsync(SyncRun run, EpisodeItem episode, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(episode.Id) || episode.IndexNumber is null)
        {
            run.NoteUnfamiliar("Episode", episode.Id);
            return; // cannot name reliably without an episode number
        }

        string? folderName = null;
        if (!string.IsNullOrEmpty(episode.SeriesId))
        {
            run.SeriesFolders.TryGetValue(episode.SeriesId!, out folderName);
        }

        if (string.IsNullOrEmpty(folderName))
        {
            if (string.IsNullOrWhiteSpace(episode.SeriesName))
            {
                run.NoteUnfamiliar("Episode", episode.Id);
                return;
            }

            folderName = Sanitize(episode.SeriesName!);
        }

        var season = episode.ParentIndexNumber ?? 1;
        var name = $"{folderName} S{season:D2}E{episode.IndexNumber.Value:D2}";
        var title = Path.Combine(ShowsFolder, folderName!);
        var strmPath = Path.Combine(run.Config.SyncDirectory, title, $"Season {season:D2}", name + ".strm");
        if (await WriteLinkAsync(run, "Episode", strmPath, episode.Id!, title, name, ct).ConfigureAwait(false))
        {
            await WriteNfoAsync(
                run, Path.ChangeExtension(strmPath, ".nfo"), BuildEpisodeNfo(episode, season), title, !run.Full, ct).ConfigureAwait(false);
        }
    }

    // --------------------------------------------------------------- audiobooks

    /// <summary>
    /// Writes all audiobooks of a library. A book in one file becomes one link. One in parts gets a
    /// link for each, numbered in listening order.
    /// </summary>
    private async Task SyncBooksAsync(SyncRun run, string lib, CancellationToken ct)
    {
        var files = new List<AudioItem>();
        await ForEachItemAsync<AudioItem>(
            run, lib, AudioType, MetadataFields + ",Chapters", string.Empty, null,
            x =>
            {
                files.Add(x);
                return Task.CompletedTask;
            },
            ct).ConfigureAwait(false);

        var usable = files.Where(x => !string.IsNullOrEmpty(x.Id) && !string.IsNullOrWhiteSpace(x.Name)).DistinctBy(x => x.Id).ToList();
        var albums = (await FetchByIdAsync<AudioItem>(
                run.Config, "MusicAlbum,Book", MetadataFields, usable.Select(x => x.AlbumId).OfType<string>().Where(x => x.Length > 0).Distinct(), ct)
            .ConfigureAwait(false)).Where(x => !string.IsNullOrEmpty(x.Id)).DistinctBy(x => x.Id).ToDictionary(x => x.Id!, StringComparer.Ordinal);

        foreach (var parts in usable.GroupBy(BookKey, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                albums.TryGetValue(parts.First().AlbumId ?? string.Empty, out var album);
                await WriteBookAsync(run, album, InListeningOrder(parts), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                run.Report.Failed++;
                _logger.LogWarning(ex, "Emby Bridge: failed to write an audiobook");
            }
        }
    }

    /// <summary>Files with the same key belong to one book. A file that names no book is one by itself.</summary>
    private static string BookKey(AudioItem file)
        => !string.IsNullOrEmpty(file.AlbumId) ? "id|" + file.AlbumId
            : !string.IsNullOrWhiteSpace(file.Album) ? $"name|{file.Album}|{Authors(file).FirstOrDefault()}"
            : "file|" + file.Id;

    private static List<AudioItem> InListeningOrder(IEnumerable<AudioItem> parts)
        => parts.OrderBy(x => x.ParentIndexNumber ?? 0)
            .ThenBy(x => x.IndexNumber ?? int.MaxValue)
            .ThenBy(x => Regex.Replace(x.Name!, "[0-9]+", m => m.Value.PadLeft(12, '0')), StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static List<string> Authors(AudioItem item)
    {
        var names = Names(item.AlbumArtists);
        return names.Count > 0 ? names : (item.Artists ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
    }

    private static List<string> Names(List<NamedItem>? people)
        => (people ?? []).Select(x => x.Name).OfType<string>().Where(x => !string.IsNullOrWhiteSpace(x)).ToList();

    private static async Task WriteBookAsync(SyncRun run, AudioItem? album, List<AudioItem> parts, CancellationToken ct)
    {
        var first = parts[0];
        var authors = album is null ? [] : Authors(album);
        var name = new[] { album?.Name, first.Album, first.Name }.First(x => !string.IsNullOrWhiteSpace(x))!;
        var book = new BookDetails
        {
            Title = name,
            Book = name,
            Authors = authors.Count > 0 ? authors : Authors(first),
            Narrators = Names(first.Composers),
            Genres = album?.Genres.Count > 0 ? album.Genres : first.Genres,
            Year = album?.ProductionYear ?? first.ProductionYear,
            Overview = string.IsNullOrEmpty(album?.Overview) ? first.Overview : album.Overview
        };

        // Another edition can have the same title and author.
        var folderName = Shorten(Sanitize(book.Authors.Count > 0 ? $"{name} - {book.Authors[0]}" : name));
        if (!run.BookFolders.Add(folderName))
        {
            folderName += $" [{Sanitize(album?.Id ?? first.Id!)}]";
            run.BookFolders.Add(folderName);
        }

        var title = Path.Combine(BooksFolder, folderName);
        var dir = Path.Combine(run.Config.SyncDirectory, title);
        var bookFile = Path.Combine(dir, BookFolder.BookFile);
        var single = parts.Count == 1;
        for (var i = 0; i < parts.Count; i++)
        {
            var file = parts[i];
            var fileName = single
                ? folderName
                : Shorten((i + 1).ToString("D3", CultureInfo.InvariantCulture) + " - " + Sanitize(file.Name!));
            var path = Path.Combine(dir, fileName + ".strm");
            var shown = single ? folderName : $"{folderName}: {file.Name}";
            if (!await WriteLinkAsync(run, AudioType, path, file.Id!, title, shown, ct).ConfigureAwait(false))
            {
                continue;
            }

            var details = book with
            {
                Title = single ? name : file.Name!,
                Overview = single ? book.Overview : null,
                Part = single ? null : i + 1,
                Ticks = file.RunTimeTicks,
                Chapters = (file.Chapters ?? [])
                    .Where(x => x.MarkerType is null or "Chapter")
                    .Select((x, n) => (x.StartPositionTicks, string.IsNullOrWhiteSpace(x.Name) ? $"Chapter {n + 1}" : x.Name)).ToList()
            };
            await WriteNfoAsync(run, Path.ChangeExtension(path, ".nfo"), Serialize(details.ToXml(Clean)), title, true, ct).ConfigureAwait(false);
        }

        if (!single)
        {
            Directory.CreateDirectory(dir);
            await WriteNfoAsync(run, bookFile, Serialize(book.ToXml(Clean)), title, true, ct).ConfigureAwait(false);
        }
        else if (File.Exists(bookFile))
        {
            File.Delete(bookFile);
            run.Changed.Add(title);
        }

        var cover = album?.ImageTags.ContainsKey("Primary") == true ? album : first;
        run.QueueArtwork(cover.Id!, title, cover.ImageTags, []);
    }

    /// <summary>Keeps a name within what file systems allow, with room for an extension.</summary>
    private static string Shorten(string name)
    {
        const int Limit = 200; // bytes
        if (Encoding.UTF8.GetByteCount(name) <= Limit)
        {
            return name;
        }

        var kept = new StringBuilder();
        var size = 0;
        foreach (var rune in name.EnumerateRunes())
        {
            size += rune.Utf8SequenceLength;
            if (size > Limit)
            {
                break;
            }

            kept.Append(rune);
        }

        return kept.ToString().TrimEnd(' ', '.');
    }

    // ----------------------------------------------------------------- removals

    /// <summary>
    /// Removes titles that are gone from Emby, or that moved to another file name. Emby is
    /// asked about each one: a title can also be missing from the lists because its library
    /// was deselected, or because the lists shifted while they were being read.
    /// </summary>
    private async Task RemoveVanishedAsync(SyncRun run, bool allowMany, CancellationToken ct)
    {
        if (!run.Complete || run.Report.Failed > 0)
        {
            _logger.LogWarning("Emby Bridge: not everything could be compared; removing nothing this time.");
            return;
        }

        foreach (var folder in new[] { MoviesFolder, ShowsFolder, BooksFolder })
        {
            var root = Path.Combine(run.Config.SyncDirectory, folder);
            if (!Directory.Exists(root))
            {
                continue;
            }

            var total = 0;
            var moved = new List<string>();
            var unclaimed = new List<(string Path, string Id)>();
            foreach (var path in Directory.EnumerateFiles(root, "*.strm", SearchOption.AllDirectories))
            {
                total++;
                if (run.Claimed.Contains(path)
                    || StreamLink.PeekItemId(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false)) is not { } id)
                {
                    continue; // current, or not one of ours
                }

                if (run.ClaimedIds.Contains(id))
                {
                    moved.Add(path);
                }
                else
                {
                    unclaimed.Add((path, id));
                }
            }

            var gone = moved;
            if (unclaimed.Count > 0)
            {
                var present = await FindPresentAsync(run, unclaimed.Select(x => x.Id).ToList(), ct).ConfigureAwait(false);
                if (present is null)
                {
                    run.Report.Message = "Emby did not answer properly when asked about missing titles, so none were removed.";
                    continue;
                }

                var vanished = unclaimed.Where(x => !present.Contains(x.Id)).Select(x => x.Path).ToList();
                if (!allowMany && vanished.Count > Math.Max(RemovalFloor, total / RemovalShare))
                {
                    run.Report.HeldBack += vanished.Count;
                    run.Report.Message = "An unusually large number of titles has gone from Emby, so they were kept.";
                    _logger.LogWarning(
                        "Emby Bridge: {Count} of {Total} files in {Folder} are gone from Emby; keeping them until you confirm on the plugin page.",
                        vanished.Count, total, folder);
                }
                else
                {
                    gone.AddRange(vanished);
                }
            }

            foreach (var path in gone)
            {
                ct.ThrowIfCancellationRequested();
                RemoveTitleFile(run, path);
                run.Report.Removed++;
            }
        }
    }

    /// <summary>Returns which of the ids Emby still has, or null when the answers make no sense.</summary>
    private async Task<HashSet<string>?> FindPresentAsync(SyncRun run, List<string> ids, CancellationToken ct)
    {
        // Something that certainly exists goes along with each question.
        if (run.ClaimedIds.FirstOrDefault() is not { } control)
        {
            return null;
        }

        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var batch in ids.Distinct(StringComparer.Ordinal).Chunk(IdBatch))
        {
            var answer = await FetchByIdAsync<TitleProbe>(run.Config, "Movie,Episode,Audio", string.Empty, [control, .. batch], ct).ConfigureAwait(false);
            var found = answer.Select(x => x.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
            if (!found.Contains(control))
            {
                return null;
            }

            present.UnionWith(found);
        }

        return present;
    }

    /// <summary>Removes the folders of a removed title, unless they hold files the sync did not write.</summary>
    private static void RemoveEmptyFolders(string dir, string root)
    {
        while (dir.Length > root.Length)
        {
            var entries = Directory.GetFileSystemEntries(dir);
            if (entries.Any(x => !OwnFiles.Contains(Path.GetFileName(x)) || Directory.Exists(x)))
            {
                return;
            }

            foreach (var file in entries)
            {
                File.Delete(file);
            }

            Directory.Delete(dir);
            dir = Path.GetDirectoryName(dir)!;
        }
    }

    /// <summary>
    /// Two Emby items can map to one file name. When only changes are fetched, a newcomer
    /// takes the file over only if the item that has it is gone, as after a file was replaced.
    /// </summary>
    private async Task SettleContestedAsync(SyncRun run, CancellationToken ct)
    {
        if (run.Contested.Count == 0
            || await FindPresentAsync(run, run.Contested.Select(x => x.OldId).ToList(), ct).ConfigureAwait(false) is not { } present)
        {
            return;
        }

        foreach (var (path, oldId, newId, title) in run.Contested.Where(x => !present.Contains(x.OldId)))
        {
            await File.WriteAllTextAsync(path, StreamLink.Build(run.BaseUrl, newId, title.StartsWith(BooksFolder + Path.DirectorySeparatorChar, StringComparison.Ordinal)), ct).ConfigureAwait(false);
            await RemoveEarlierFileAsync(run, newId, path, ct).ConfigureAwait(false);
            run.Files.Remove(oldId);
            run.Changed.Add(title);
            run.Report.Updated++;
        }
    }

    // ------------------------------------------------------------------ artwork

    /// <returns>Whether it gave up early.</returns>
    private async Task<bool> FetchArtworkAsync(SyncRun run, CancellationToken ct)
    {
        int done = 0, fetched = 0, failed = 0, failuresInARow = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await Parallel.ForEachAsync(
                run.Artwork,
                new ParallelOptions { MaxDegreeOfParallelism = ArtworkDownloads, CancellationToken = stop.Token },
                async (image, token) =>
                {
                    try
                    {
                        if (await DownloadWithReauth(run.Config, image, token).ConfigureAwait(false))
                        {
                            Interlocked.Increment(ref fetched);
                            run.ArtworkArrived(image.Title);
                        }

                        Interlocked.Exchange(ref failuresInARow, 0);
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        _logger.LogDebug(ex, "Emby Bridge: could not fetch {Path}", image.Path);
                        Interlocked.Increment(ref failed);
                        if (Interlocked.Increment(ref failuresInARow) >= ArtworkFailureLimit)
                        {
                            await stop.CancelAsync().ConfigureAwait(false);
                        }
                    }

                    run.ReportArtwork(Interlocked.Increment(ref done));
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Emby Bridge: {Count} images in a row failed; leaving the rest for the next sync.", ArtworkFailureLimit);
            return true;
        }
        finally
        {
            run.Report.Images = fetched;
            run.Report.ImagesFailed = failed;
        }

        return false;
    }

    private async Task<bool> DownloadWithReauth(PluginConfiguration c, ArtworkJob image, CancellationToken ct)
    {
        var url = $"{c.ServerUrl}/emby/Items/{Uri.EscapeDataString(image.ItemId)}/{image.Query}";
        var token = c.AccessToken;
        try
        {
            return await _connect.TryDownloadAsync(url, token, c.DeviceId, image.Path, ct).ConfigureAwait(false);
        }
        catch (ConnectClient.ConnectException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            await _session.RenewAsync(token, ct).ConfigureAwait(false);
            return await _connect.TryDownloadAsync(url, c.AccessToken, c.DeviceId, image.Path, ct).ConfigureAwait(false);
        }
    }

    // -------------------------------------------------------------------- links

    /// <summary>
    /// Writes a .strm file unless it already holds the right link. An outdated link (other
    /// base URL, or signed with an earlier secret) is replaced.
    /// </summary>
    /// <returns>Whether the item has this file, which it does not when another one came first.</returns>
    private static async Task<bool> WriteLinkAsync(
        SyncRun run, string type, string path, string itemId, string title, string name, CancellationToken ct)
    {
        if (!run.Claimed.Add(path))
        {
            if (!run.ClaimedIds.Contains(itemId))
            {
                run.NoteUnfamiliar(type, itemId);
            }

            return false;
        }

        var link = StreamLink.Build(run.BaseUrl, itemId, type == AudioType);
        var current = File.Exists(path) ? await File.ReadAllTextAsync(path, ct).ConfigureAwait(false) : null;
        if (string.Equals(current, link, StringComparison.Ordinal))
        {
            run.ClaimedIds.Add(itemId);
            run.Files[itemId] = Path.GetRelativePath(run.Config.SyncDirectory, path);
            return true;
        }

        run.NoteUnfamiliar(type, itemId);
        if (!run.Full && StreamLink.PeekItemId(current) is { } other && other != itemId)
        {
            run.Contested.Add((path, other, itemId, title));
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, link, ct).ConfigureAwait(false);
        run.ClaimedIds.Add(itemId);
        run.Changed.Add(title);
        if (await RemoveEarlierFileAsync(run, itemId, path, ct).ConfigureAwait(false))
        {
            run.Report.Updated++;
        }
        else if (current is null)
        {
            run.Report.Added++;
            if (run.Report.AddedNames.Count < NamesShown)
            {
                run.Report.AddedNames.Add(name);
            }
        }
        else
        {
            run.Report.Updated++;
        }

        return true;
    }

    /// <summary>Removes the file an item had under another name, and notes the new one.</summary>
    /// <returns>Whether there was one.</returns>
    private static async Task<bool> RemoveEarlierFileAsync(SyncRun run, string itemId, string path, CancellationToken ct)
    {
        run.Files.TryGetValue(itemId, out var earlier);
        run.Files[itemId] = Path.GetRelativePath(run.Config.SyncDirectory, path);
        var full = earlier is null ? null : Path.Combine(run.Config.SyncDirectory, earlier);
        if (full is null
            || string.Equals(full, path, StringComparison.Ordinal)
            || !File.Exists(full)
            || StreamLink.PeekItemId(await File.ReadAllTextAsync(full, ct).ConfigureAwait(false)) != itemId)
        {
            return false;
        }

        RemoveTitleFile(run, full);
        return true;
    }

    private static void RemoveTitleFile(SyncRun run, string path)
    {
        var parts = Path.GetRelativePath(run.Config.SyncDirectory, path).Split(Path.DirectorySeparatorChar);
        run.Changed.Add(Path.Combine(parts[0], parts[1]));
        File.Delete(path);
        File.Delete(Path.ChangeExtension(path, ".nfo"));
        RemoveEmptyFolders(Path.GetDirectoryName(path)!, Path.Combine(run.Config.SyncDirectory, parts[0]));
    }

    private static async Task WriteNfoAsync(
        SyncRun run, string path, string content, string title, bool replace, CancellationToken ct)
    {
        var exists = File.Exists(path);
        if (exists
            && (!replace || string.Equals(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), content, StringComparison.Ordinal)))
        {
            return;
        }

        await File.WriteAllTextAsync(path, content, ct).ConfigureAwait(false);
        run.Report.Updated += exists ? 1 : 0;
        run.Changed.Add(title);
    }

    private static string FolderName(string name, int? year)
        => Sanitize(year is > 0 ? $"{name} ({year})" : name);

    // --------------------------------------------------------------- transport

    /// <summary>Fetches a page, retrying when the server is briefly unavailable.</summary>
    private async Task<ItemsResult<T>> FetchPageAsync<T>(
        PluginConfiguration c, string lib, string includeTypes, string fields, string filter,
        int startIndex, int limit, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await FetchPageWithReauth<T>(c, lib, includeTypes, fields, filter, startIndex, limit, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < PageAttempts && !ct.IsCancellationRequested && IsTransient(ex))
            {
                _logger.LogWarning("Emby Bridge: a page failed ({Message}); trying again.", ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Fetches items by id, wherever they are. Ones that do not exist are left out.</summary>
    private async Task<List<T>> FetchByIdAsync<T>(
        PluginConfiguration c, string includeTypes, string fields, IEnumerable<string> ids, CancellationToken ct)
    {
        var found = new List<T>();
        foreach (var batch in ids.Chunk(IdBatch + 1))
        {
            var filter = "Ids=" + string.Join(',', batch.Select(Uri.EscapeDataString));
            found.AddRange((await FetchPageAsync<T>(c, string.Empty, includeTypes, fields, filter, 0, batch.Length, ct).ConfigureAwait(false)).Items);
        }

        return found;
    }

    private static bool IsTransient(Exception ex)
        => ex is HttpRequestException or TaskCanceledException
            || (ex is ConnectClient.ConnectException e
                && ((int)e.StatusCode >= 500 || e.StatusCode == HttpStatusCode.TooManyRequests));

    private async Task<ItemsResult<T>> FetchPageWithReauth<T>(
        PluginConfiguration c, string lib, string includeTypes, string fields, string filter,
        int startIndex, int limit, CancellationToken ct)
    {
        var token = c.AccessToken;
        try
        {
            return await _connect.GetItemsPageAsync<T>(
                c.ServerUrl, c.LocalUserId, c.AccessToken, lib, includeTypes, fields, filter, startIndex, limit, c.DeviceId, ct)
                .ConfigureAwait(false);
        }
        catch (ConnectClient.ConnectException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            await _session.RenewAsync(token, ct).ConfigureAwait(false);
            return await _connect.GetItemsPageAsync<T>(
                c.ServerUrl, c.LocalUserId, c.AccessToken, lib, includeTypes, fields, filter, startIndex, limit, c.DeviceId, ct)
                .ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<ServerView>> GetViewsWithReauth(PluginConfiguration c, CancellationToken ct)
    {
        var token = c.AccessToken;
        try
        {
            return await _connect.GetViewsAsync(c.ServerUrl, c.LocalUserId, c.AccessToken, c.DeviceId, ct)
                .ConfigureAwait(false);
        }
        catch (ConnectClient.ConnectException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            await _session.RenewAsync(token, ct).ConfigureAwait(false);
            return await _connect.GetViewsAsync(c.ServerUrl, c.LocalUserId, c.AccessToken, c.DeviceId, ct)
                .ConfigureAwait(false);
        }
    }

    private async Task<int> CountAsync(PluginConfiguration c, string lib, string includeTypes, CancellationToken ct)
    {
        var page = await FetchPageAsync<CountProbe>(c, lib, includeTypes, string.Empty, string.Empty, 0, 0, ct).ConfigureAwait(false);
        return page.TotalRecordCount;
    }

    // ------------------------------------------------------------------- nfo

    private static string BuildEpisodeNfo(EpisodeItem e, int season)
    {
        var episode = new XElement(
            "episodedetails",
            new XElement("title", string.IsNullOrWhiteSpace(e.Name) ? $"Episode {e.IndexNumber}" : Clean(e.Name)),
            new XElement("season", season),
            new XElement("episode", e.IndexNumber));
        if (!string.IsNullOrEmpty(e.Overview))
        {
            episode.Add(new XElement("plot", Clean(e.Overview)));
        }

        if (e.PremiereDate is { } aired)
        {
            episode.Add(new XElement("aired", aired.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        }

        return Serialize(episode);
    }

    /// <summary>Drops characters XML cannot hold, which would otherwise fail the whole file.</summary>
    private static string Clean(string text)
        => string.Concat(text.EnumerateRunes()
            .Where(x => x.Value is 0x9 or 0xA or 0xD or (>= 0x20 and not 0xFFFE and not 0xFFFF)));

    private static string BuildMovieNfo(MovieItem m)
    {
        var movie = new XElement("movie");
        AddDetails(movie, m);
        if (m.RunTimeTicks is { } ticks && ticks > 0)
        {
            movie.Add(new XElement("runtime", (int)TimeSpan.FromTicks(ticks).TotalMinutes));
        }

        return Serialize(movie);
    }

    private static string BuildTvshowNfo(SeriesItem s)
    {
        var tvshow = new XElement("tvshow");
        AddDetails(tvshow, s);
        return Serialize(tvshow);
    }

    private static void AddDetails(XElement root, TitleItem item)
    {
        root.Add(new XElement("title", Clean(item.Name!)));
        if (item.ProductionYear is > 0)
        {
            root.Add(new XElement("year", item.ProductionYear));
        }

        if (!string.IsNullOrEmpty(item.Overview))
        {
            root.Add(new XElement("plot", Clean(item.Overview)));
        }

        if (item.CommunityRating is { } rating)
        {
            root.Add(new XElement("rating", rating.ToString(CultureInfo.InvariantCulture)));
        }

        if (!string.IsNullOrEmpty(item.OfficialRating))
        {
            root.Add(new XElement("mpaa", item.OfficialRating));
        }

        foreach (var genre in item.Genres)
        {
            root.Add(new XElement("genre", Clean(genre)));
        }

        AddUniqueIds(root, item.ProviderIds);
    }

    private static void AddUniqueIds(XElement root, IReadOnlyDictionary<string, string> providerIds)
    {
        AddUniqueId(root, providerIds, "Imdb", "imdb", isDefault: true);
        AddUniqueId(root, providerIds, "Tmdb", "tmdb", isDefault: false);
        AddUniqueId(root, providerIds, "Tvdb", "tvdb", isDefault: false);
    }

    private static void AddUniqueId(
        XElement root, IReadOnlyDictionary<string, string> providerIds, string providerKey, string type, bool isDefault)
    {
        if (!providerIds.TryGetValue(providerKey, out var value) || string.IsNullOrEmpty(value))
        {
            return;
        }

        var element = new XElement("uniqueid", value, new XAttribute("type", type));
        if (isDefault)
        {
            element.Add(new XAttribute("default", "true"));
        }

        root.Add(element);
        if (type == "imdb")
        {
            root.Add(new XElement("id", value));
        }
    }

    private static string Serialize(XElement root)
    {
        var doc = new XDocument(new XDeclaration("1.0", "utf-8", "yes"), root);
        return doc.Declaration + Environment.NewLine + doc;
    }

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            sb.Append(Array.IndexOf(invalid, ch) >= 0 ? ' ' : ch);
        }

        var cleaned = sb.ToString().Trim().TrimEnd('.').Trim();
        while (cleaned.Contains("  ", StringComparison.Ordinal))
        {
            cleaned = cleaned.Replace("  ", " ", StringComparison.Ordinal);
        }

        return string.IsNullOrEmpty(cleaned) ? "Unknown" : cleaned;
    }

    /// <summary>Minimal shape for count-only (Limit=0) requests.</summary>
    private sealed class CountProbe
    {
    }

    /// <summary>Minimal shape for asking which items exist.</summary>
    private sealed class TitleProbe : TitleItem
    {
    }

    private sealed record ArtworkJob(string ItemId, string Query, string Path, string Title);

    /// <summary>What one run of the task keeps track of.</summary>
    private sealed class SyncRun
    {
        // Links and metadata are quick; most of the time goes on artwork.
        private const double CatalogueShare = 40;

        private readonly IProgress<double> _progress;
        private readonly Dictionary<string, HashSet<string>> _unfamiliar = new(StringComparer.Ordinal);

        public SyncRun(PluginConfiguration config, string baseUrl, IProgress<double> progress)
        {
            Config = config;
            BaseUrl = baseUrl;
            _progress = progress;
        }

        public PluginConfiguration Config { get; }

        public string BaseUrl { get; }

        public SyncReport Report { get; } = new() { Started = DateTime.UtcNow };

        /// <summary>Gets or sets a value indicating whether everything is compared, not only what changed.</summary>
        public bool Full { get; set; }

        /// <summary>Gets or sets a value indicating whether every page Emby promised arrived.</summary>
        public bool Complete { get; set; } = true;

        public long Total { get; set; }

        public long Processed { get; private set; }

        /// <summary>
        /// Gets the files this run is responsible for. Two remote items can map to one file
        /// name; the first keeps it, otherwise they would overwrite each other on every sync.
        /// </summary>
        public HashSet<string> Claimed { get; } = new(StringComparer.Ordinal);

        /// <summary>Gets the Emby items seen in this run that have a file.</summary>
        public HashSet<string> ClaimedIds { get; } = new(StringComparer.Ordinal);

        /// <summary>Gets the file of each Emby item, relative to the sync directory, as of now.</summary>
        public Dictionary<string, string> Files { get; init; } = new(StringComparer.Ordinal);

        /// <summary>Gets the folder names of series, by Emby id.</summary>
        public Dictionary<string, string> SeriesFolders { get; } = new(StringComparer.Ordinal);

        /// <summary>Gets the folder names of the audiobooks seen in this run.</summary>
        public HashSet<string> BookFolders { get; } = new(StringComparer.Ordinal);

        /// <summary>Gets the ids of series that had no folder.</summary>
        public List<string> NewSeries { get; } = new();

        /// <summary>Gets the files that belong to one item and are wanted by another.</summary>
        public List<(string Path, string OldId, string NewId, string Title)> Contested { get; } = new();

        /// <summary>Gets the title folders with changes, relative to the sync directory.</summary>
        public HashSet<string> Changed { get; } = new(StringComparer.Ordinal);

        public List<ArtworkJob> Artwork { get; } = new();

        /// <summary>
        /// Notes an item that no file on disk pointed at. There are at least as many as Emby has
        /// gained, or its list of changes is missing some.
        /// </summary>
        public void NoteUnfamiliar(string type, string? id)
        {
            if (!_unfamiliar.TryGetValue(type, out var ids))
            {
                _unfamiliar[type] = ids = new HashSet<string>(StringComparer.Ordinal);
            }

            ids.Add(id ?? string.Empty);
        }

        public int UnfamiliarCount(string type) => _unfamiliar.TryGetValue(type, out var ids) ? ids.Count : 0;

        /// <summary>Forgets what was seen, but not what was done, before checking everything.</summary>
        public void StartOver()
        {
            Claimed.Clear();
            ClaimedIds.Clear();
            SeriesFolders.Clear();
            NewSeries.Clear();
            BookFolders.Clear();
            Contested.Clear();
            Artwork.Clear();
            Processed = 0;
            Complete = true;
        }

        public void Bump()
        {
            Processed++;
            _progress.Report(Math.Min(CatalogueShare, Processed * CatalogueShare / Math.Max(Total, 1)));
        }

        public void ReportArtwork(int done)
            => _progress.Report(CatalogueShare + (done * (99 - CatalogueShare) / Artwork.Count));

        public void ArtworkArrived(string title)
        {
            lock (Changed)
            {
                Changed.Add(title);
            }
        }

        public void QueueArtwork(
            string itemId, string title, IReadOnlyDictionary<string, string> imageTags, IReadOnlyCollection<string> backdropTags)
        {
            var dir = Path.Combine(Config.SyncDirectory, title);
            var poster = Path.Combine(dir, "poster.jpg");
            if (imageTags.ContainsKey("Primary") && !File.Exists(poster))
            {
                Artwork.Add(new ArtworkJob(itemId, PosterQuery, poster, title));
            }

            var fanart = Path.Combine(dir, "fanart.jpg");
            if (backdropTags.Count > 0 && !File.Exists(fanart))
            {
                Artwork.Add(new ArtworkJob(itemId, FanartQuery, fanart, title));
            }
        }
    }
}
