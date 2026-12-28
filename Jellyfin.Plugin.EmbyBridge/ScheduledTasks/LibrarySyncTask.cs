using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Jellyfin.Plugin.EmbyBridge.Configuration;
using Jellyfin.Plugin.EmbyBridge.EmbyConnect;
using Jellyfin.Plugin.EmbyBridge.EmbyConnect.Models;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EmbyBridge.ScheduledTasks;

/// <summary>
/// Writes a playback-only catalogue for the selected remote Emby libraries.
/// Movies: folder-per-movie (.strm + movie.nfo + artwork). TV: series folders with a
/// tvshow.nfo (provider ids) and SxxEyy .strm files per episode — lean, no per-episode
/// .nfo or artwork (Jellyfin scrapes episode detail from the ids). Incremental and
/// paced. No media is downloaded. Movies and TV go to separate subfolders, because a
/// Jellyfin library only recognises one of the two. Links and metadata for everything are
/// written first, so all titles are playable early; artwork, the slow part, follows.
/// </summary>
public class LibrarySyncTask : IScheduledTask
{
    /// <summary>The subfolder of the sync directory that holds movies.</summary>
    public const string MoviesFolder = "Movies";

    /// <summary>The subfolder of the sync directory that holds TV series.</summary>
    public const string ShowsFolder = "Shows";

    private const int PageSize = 200;
    private const int PageDelayMs = 150; // gentle pacing between pages
    private const int PageAttempts = 4;
    private const int ArtworkDownloads = 4; // at the same time
    private const int ArtworkFailureLimit = 40; // in a row

    // Screen-sized copies: the originals can be several MB each.
    private const string PosterQuery = "Images/Primary?maxWidth=500&quality=85&format=jpg";
    private const string FanartQuery = "Images/Backdrop/0?maxWidth=1280&quality=80&format=jpg";

    private const string MetadataFields =
        "Overview,Genres,ProductionYear,ProviderIds,CommunityRating,OfficialRating,RunTimeTicks";

    private readonly ConnectClient _connect;
    private readonly EmbySession _session;
    private readonly ILogger<LibrarySyncTask> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibrarySyncTask"/> class.
    /// </summary>
    /// <param name="connect">The Emby Connect client.</param>
    /// <param name="session">Renews the Emby session when its token is rejected.</param>
    /// <param name="logger">The logger.</param>
    public LibrarySyncTask(ConnectClient connect, EmbySession session, ILogger<LibrarySyncTask> logger)
    {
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
        var c = Plugin.Instance!.Configuration;
        if (!c.IsServerLinked)
        {
            _logger.LogWarning("Emby Bridge: no server linked; skipping sync.");
            return;
        }

        if (string.IsNullOrWhiteSpace(c.SyncDirectory))
        {
            _logger.LogWarning("Emby Bridge: no sync directory configured; skipping sync.");
            return;
        }

        if (c.SelectedLibraryIds is null || c.SelectedLibraryIds.Length == 0)
        {
            _logger.LogWarning("Emby Bridge: no libraries selected; skipping sync.");
            return;
        }

        Directory.CreateDirectory(c.SyncDirectory);
        var baseUrl = string.IsNullOrWhiteSpace(c.StreamBaseUrl)
            ? "http://localhost:8096"
            : c.StreamBaseUrl.TrimEnd('/');

        // Map each selected library to its collection type (movies vs tvshows).
        var views = await GetViewsWithReauth(c, cancellationToken).ConfigureAwait(false);
        var typeById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var nameById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in views)
        {
            if (!string.IsNullOrEmpty(v.Id))
            {
                typeById[v.Id!] = v.CollectionType ?? string.Empty;
                nameById[v.Id!] = v.Name ?? v.Id!;
            }
        }

        var run = new SyncRun(c, baseUrl, progress);
        foreach (var lib in c.SelectedLibraryIds)
        {
            var name = nameById.GetValueOrDefault(lib, lib);
            if (IsTv(typeById, lib))
            {
                var series = await CountAsync(c, lib, "Series", cancellationToken).ConfigureAwait(false);
                var episodes = await CountAsync(c, lib, "Episode", cancellationToken).ConfigureAwait(false);
                run.Total += series + episodes;
                _logger.LogInformation(
                    "Emby Bridge: library {Name} has {Series} series, {Episodes} episodes.", name, series, episodes);
            }
            else
            {
                var movies = await CountAsync(c, lib, "Movie", cancellationToken).ConfigureAwait(false);
                run.Total += movies;
                _logger.LogInformation("Emby Bridge: library {Name} has {Movies} movies.", name, movies);
            }
        }

        foreach (var lib in c.SelectedLibraryIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsTv(typeById, lib))
            {
                await SyncTvLibraryAsync(run, lib, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await ForEachItemAsync<MovieItem>(
                    run, lib, "Movie", MetadataFields, m => WriteMovieAsync(run, m, cancellationToken), cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        _logger.LogInformation(
            "Emby Bridge: links and metadata done: {Written} written, {Skipped} skipped, {Processed} processed. {Artwork} images to fetch.",
            run.Written, run.Processed - run.Written, run.Processed, run.Artwork.Count);

        var fetched = await FetchArtworkAsync(run, cancellationToken).ConfigureAwait(false);

        progress.Report(100);
        _logger.LogInformation(
            "Emby Bridge sync complete: {Written} written, {Skipped} skipped, {Processed} processed, {Fetched} images fetched.",
            run.Written, run.Processed - run.Written, run.Processed, fetched);
    }

    private static bool IsTv(IReadOnlyDictionary<string, string> typeById, string lib)
        => typeById.TryGetValue(lib, out var t) && string.Equals(t, "tvshows", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Runs an action on every item of a type in a library, page by page. One bad item is
    /// logged and skipped.
    /// </summary>
    private async Task ForEachItemAsync<T>(
        SyncRun run, string lib, string type, string fields, Func<T, Task<bool>> write, CancellationToken ct)
    {
        var startIndex = 0;
        while (true)
        {
            var page = await FetchPageAsync<T>(run.Config, lib, type, fields, startIndex, PageSize, ct).ConfigureAwait(false);
            if (page.Items.Count == 0)
            {
                break;
            }

            foreach (var item in page.Items)
            {
                ct.ThrowIfCancellationRequested();
                var didWrite = false;
                try
                {
                    didWrite = await write(item).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Emby Bridge: failed to write a {Type}", type);
                }

                run.Bump(didWrite);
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

    private static async Task<bool> WriteMovieAsync(SyncRun run, MovieItem movie, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(movie.Id) || string.IsNullOrWhiteSpace(movie.Name))
        {
            return false;
        }

        var folderName = FolderName(movie.Name!, movie.ProductionYear);
        var dir = Path.Combine(run.Config.SyncDirectory, MoviesFolder, folderName);
        var strmPath = Path.Combine(dir, folderName + ".strm");
        if (!run.Claimed.Add(strmPath))
        {
            return false;
        }

        var written = await WriteLinkAsync(strmPath, run.BaseUrl, movie.Id!, ct).ConfigureAwait(false);
        var nfoPath = Path.Combine(dir, "movie.nfo");
        if (!File.Exists(nfoPath))
        {
            await File.WriteAllTextAsync(nfoPath, BuildMovieNfo(movie), ct).ConfigureAwait(false);
            written = true;
        }

        run.QueueArtwork(movie.Id!, dir, movie.ImageTags, movie.BackdropImageTags);
        return written;
    }

    // ----------------------------------------------------------------------- tv

    private async Task SyncTvLibraryAsync(SyncRun run, string lib, CancellationToken ct)
    {
        // Pass 1: series -> folder name map + tvshow.nfo.
        var seriesFolders = new Dictionary<string, string>(StringComparer.Ordinal);
        await ForEachItemAsync<SeriesItem>(
            run, lib, "Series", MetadataFields, x => WriteSeriesAsync(run, x, seriesFolders, ct), ct).ConfigureAwait(false);

        // Pass 2: episodes -> SxxEyy .strm + .nfo in the right season folder.
        await ForEachItemAsync<EpisodeItem>(
            run, lib, "Episode", "Overview,PremiereDate", x => WriteEpisodeAsync(run, x, seriesFolders, ct), ct)
            .ConfigureAwait(false);
    }

    private static async Task<bool> WriteSeriesAsync(
        SyncRun run, SeriesItem series, IDictionary<string, string> seriesFolders, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(series.Id) || string.IsNullOrWhiteSpace(series.Name))
        {
            return false;
        }

        var folderName = FolderName(series.Name!, series.ProductionYear);
        seriesFolders[series.Id!] = folderName;

        var dir = Path.Combine(run.Config.SyncDirectory, ShowsFolder, folderName);
        var nfoPath = Path.Combine(dir, "tvshow.nfo");
        if (!run.Claimed.Add(nfoPath))
        {
            return false;
        }

        run.QueueArtwork(series.Id!, dir, series.ImageTags, series.BackdropImageTags);

        // Files from before 1.2 hold ids only; replace those.
        if (File.Exists(nfoPath)
            && (string.IsNullOrEmpty(series.Overview)
                || (await File.ReadAllTextAsync(nfoPath, ct).ConfigureAwait(false)).Contains("<plot>", StringComparison.Ordinal)))
        {
            return false;
        }

        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(nfoPath, BuildTvshowNfo(series), ct).ConfigureAwait(false);
        return true;
    }

    private static async Task<bool> WriteEpisodeAsync(
        SyncRun run, EpisodeItem episode, IReadOnlyDictionary<string, string> seriesFolders, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(episode.Id) || episode.IndexNumber is null)
        {
            return false; // cannot name reliably without an episode number
        }

        string? folderName = null;
        if (!string.IsNullOrEmpty(episode.SeriesId))
        {
            seriesFolders.TryGetValue(episode.SeriesId!, out folderName);
        }

        if (string.IsNullOrEmpty(folderName))
        {
            if (string.IsNullOrWhiteSpace(episode.SeriesName))
            {
                return false;
            }

            folderName = Sanitize(episode.SeriesName!);
        }

        var season = episode.ParentIndexNumber ?? 1;
        var strmPath = Path.Combine(
            run.Config.SyncDirectory, ShowsFolder, folderName!, $"Season {season:D2}",
            $"{folderName} S{season:D2}E{episode.IndexNumber.Value:D2}.strm");
        if (!run.Claimed.Add(strmPath))
        {
            return false;
        }

        var written = await WriteLinkAsync(strmPath, run.BaseUrl, episode.Id!, ct).ConfigureAwait(false);
        var nfoPath = Path.ChangeExtension(strmPath, ".nfo");
        if (!File.Exists(nfoPath))
        {
            await File.WriteAllTextAsync(nfoPath, BuildEpisodeNfo(episode, season), ct).ConfigureAwait(false);
            written = true;
        }

        return written;
    }

    // ------------------------------------------------------------------ artwork

    private async Task<int> FetchArtworkAsync(SyncRun run, CancellationToken ct)
    {
        int done = 0, fetched = 0, failuresInARow = 0;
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
                        }

                        Interlocked.Exchange(ref failuresInARow, 0);
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        _logger.LogDebug(ex, "Emby Bridge: could not fetch {Path}", image.Path);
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
        }

        return fetched;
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
    private static async Task<bool> WriteLinkAsync(
        string path, string baseUrl, string itemId, CancellationToken ct)
    {
        var link = StreamLink.Build(baseUrl, itemId);
        if (File.Exists(path)
            && string.Equals(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), link, StringComparison.Ordinal))
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, link, ct).ConfigureAwait(false);
        return true;
    }

    private static string FolderName(string name, int? year)
        => Sanitize(year is > 0 ? $"{name} ({year})" : name);

    // --------------------------------------------------------------- transport

    /// <summary>Fetches a page, retrying when the server is briefly unavailable.</summary>
    private async Task<ItemsResult<T>> FetchPageAsync<T>(
        PluginConfiguration c, string lib, string includeTypes, string fields,
        int startIndex, int limit, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await FetchPageWithReauth<T>(c, lib, includeTypes, fields, startIndex, limit, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < PageAttempts && !ct.IsCancellationRequested && IsTransient(ex))
            {
                _logger.LogWarning("Emby Bridge: a page failed ({Message}); trying again.", ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransient(Exception ex)
        => ex is HttpRequestException or TaskCanceledException
            || (ex is ConnectClient.ConnectException e
                && ((int)e.StatusCode >= 500 || e.StatusCode == HttpStatusCode.TooManyRequests));

    private async Task<ItemsResult<T>> FetchPageWithReauth<T>(
        PluginConfiguration c, string lib, string includeTypes, string fields,
        int startIndex, int limit, CancellationToken ct)
    {
        var token = c.AccessToken;
        try
        {
            return await _connect.GetItemsPageAsync<T>(
                c.ServerUrl, c.LocalUserId, c.AccessToken, lib, includeTypes, fields, startIndex, limit, c.DeviceId, ct)
                .ConfigureAwait(false);
        }
        catch (ConnectClient.ConnectException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            await _session.RenewAsync(token, ct).ConfigureAwait(false);
            return await _connect.GetItemsPageAsync<T>(
                c.ServerUrl, c.LocalUserId, c.AccessToken, lib, includeTypes, fields, startIndex, limit, c.DeviceId, ct)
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
        var page = await FetchPageAsync<CountProbe>(c, lib, includeTypes, string.Empty, 0, 0, ct).ConfigureAwait(false);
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

    private sealed record ArtworkJob(string ItemId, string Query, string Path);

    /// <summary>What one run of the task keeps track of.</summary>
    private sealed class SyncRun
    {
        // Links and metadata are quick; most of the time goes on artwork.
        private const double CatalogueShare = 40;

        private readonly IProgress<double> _progress;

        public SyncRun(PluginConfiguration config, string baseUrl, IProgress<double> progress)
        {
            Config = config;
            BaseUrl = baseUrl;
            _progress = progress;
        }

        public PluginConfiguration Config { get; }

        public string BaseUrl { get; }

        public long Total { get; set; }

        public long Processed { get; private set; }

        public long Written { get; private set; }

        /// <summary>
        /// Gets the files this run is responsible for. Two remote items can map to one file
        /// name; the first keeps it, otherwise they would overwrite each other on every sync.
        /// </summary>
        public HashSet<string> Claimed { get; } = new(StringComparer.Ordinal);

        public List<ArtworkJob> Artwork { get; } = new();

        public void Bump(bool didWrite)
        {
            Processed++;
            Written += didWrite ? 1 : 0;
            _progress.Report(Math.Min(CatalogueShare, Processed * CatalogueShare / Math.Max(Total, 1)));
        }

        public void ReportArtwork(int done)
            => _progress.Report(CatalogueShare + (done * (100 - CatalogueShare) / Artwork.Count));

        public void QueueArtwork(
            string itemId, string dir, IReadOnlyDictionary<string, string> imageTags, IReadOnlyCollection<string> backdropTags)
        {
            var poster = Path.Combine(dir, "poster.jpg");
            if (imageTags.ContainsKey("Primary") && !File.Exists(poster))
            {
                Artwork.Add(new ArtworkJob(itemId, PosterQuery, poster));
            }

            var fanart = Path.Combine(dir, "fanart.jpg");
            if (backdropTags.Count > 0 && !File.Exists(fanart))
            {
                Artwork.Add(new ArtworkJob(itemId, FanartQuery, fanart));
            }
        }
    }
}
