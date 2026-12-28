using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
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
/// Jellyfin library only recognises one of the two.
/// </summary>
public class LibrarySyncTask : IScheduledTask
{
    /// <summary>The subfolder of the sync directory that holds movies.</summary>
    public const string MoviesFolder = "Movies";

    /// <summary>The subfolder of the sync directory that holds TV series.</summary>
    public const string ShowsFolder = "Shows";

    private const int PageSize = 200;
    private const int PageDelayMs = 150; // gentle pacing between pages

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
        foreach (var v in views)
        {
            if (!string.IsNullOrEmpty(v.Id))
            {
                typeById[v.Id!] = v.CollectionType ?? string.Empty;
            }
        }

        // Estimate total work for progress (lightweight count calls).
        long total = 0;
        foreach (var lib in c.SelectedLibraryIds)
        {
            if (IsTv(typeById, lib))
            {
                total += await CountAsync(c, lib, "Series", cancellationToken).ConfigureAwait(false);
                total += await CountAsync(c, lib, "Episode", cancellationToken).ConfigureAwait(false);
            }
            else
            {
                total += await CountAsync(c, lib, "Movie", cancellationToken).ConfigureAwait(false);
            }
        }

        total = Math.Max(total, 1);
        long processed = 0;
        int written = 0, skipped = 0;

        // Links written by this run. Two remote items can map to one file name; the first
        // keeps it, otherwise they would overwrite each other on every sync.
        var claimed = new HashSet<string>(StringComparer.Ordinal);

        void Bump(bool didWrite)
        {
            processed++;
            if (didWrite)
            {
                written++;
            }
            else
            {
                skipped++;
            }

            progress.Report(Math.Min(100.0, processed * 100.0 / total));
        }

        foreach (var lib in c.SelectedLibraryIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsTv(typeById, lib))
            {
                await SyncTvLibraryAsync(c, baseUrl, lib, claimed, Bump, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await SyncMovieLibraryAsync(c, baseUrl, lib, claimed, Bump, cancellationToken).ConfigureAwait(false);
            }
        }

        progress.Report(100);
        _logger.LogInformation(
            "Emby Bridge sync complete: {Written} written, {Skipped} skipped, {Processed} processed.",
            written, skipped, processed);
    }

    private static bool IsTv(IReadOnlyDictionary<string, string> typeById, string lib)
        => typeById.TryGetValue(lib, out var t) && string.Equals(t, "tvshows", StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------- movies

    private async Task SyncMovieLibraryAsync(
        PluginConfiguration c, string baseUrl, string lib, HashSet<string> claimed, Action<bool> bump, CancellationToken ct)
    {
        var startIndex = 0;
        while (true)
        {
            var page = await FetchPageWithReauth<MovieItem>(
                c, lib, "Movie",
                "Overview,Genres,ProductionYear,ProviderIds,CommunityRating,OfficialRating,RunTimeTicks",
                startIndex, PageSize, ct).ConfigureAwait(false);
            if (page.Items.Count == 0)
            {
                break;
            }

            foreach (var movie in page.Items)
            {
                ct.ThrowIfCancellationRequested();
                var didWrite = false;
                try
                {
                    didWrite = await WriteMovieAsync(c, baseUrl, movie, claimed, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Emby Bridge: failed to write movie {Name}", movie.Name);
                }

                bump(didWrite);
            }

            startIndex += page.Items.Count;
            if (startIndex >= page.TotalRecordCount)
            {
                break;
            }

            await Task.Delay(PageDelayMs, ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> WriteMovieAsync(
        PluginConfiguration c, string baseUrl, MovieItem movie, HashSet<string> claimed, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(movie.Id) || string.IsNullOrWhiteSpace(movie.Name))
        {
            return false;
        }

        var folderName = movie.ProductionYear is > 0
            ? Sanitize($"{movie.Name} ({movie.ProductionYear})")
            : Sanitize(movie.Name!);
        var dir = Path.Combine(c.SyncDirectory, MoviesFolder, folderName);
        var nfoPath = Path.Combine(dir, "movie.nfo");
        var linkWritten = await WriteLinkAsync(
            Path.Combine(dir, folderName + ".strm"), baseUrl, movie.Id!, claimed, ct).ConfigureAwait(false);
        if (File.Exists(nfoPath))
        {
            return linkWritten; // incremental: metadata and artwork are only written once
        }

        await File.WriteAllTextAsync(
            nfoPath, BuildMovieNfo(movie), ct).ConfigureAwait(false);

        if (movie.ImageTags.ContainsKey("Primary"))
        {
            await _connect.TryDownloadAsync(
                $"{c.ServerUrl}/emby/Items/{movie.Id}/Images/Primary",
                c.AccessToken, c.DeviceId, Path.Combine(dir, "poster.jpg"), ct).ConfigureAwait(false);
        }

        if (movie.BackdropImageTags.Count > 0)
        {
            await _connect.TryDownloadAsync(
                $"{c.ServerUrl}/emby/Items/{movie.Id}/Images/Backdrop/0",
                c.AccessToken, c.DeviceId, Path.Combine(dir, "fanart.jpg"), ct).ConfigureAwait(false);
        }

        return true;
    }

    // ----------------------------------------------------------------------- tv

    private async Task SyncTvLibraryAsync(
        PluginConfiguration c, string baseUrl, string lib, HashSet<string> claimed, Action<bool> bump, CancellationToken ct)
    {
        // Pass 1: series -> folder name map + tvshow.nfo (lean: ids only, Jellyfin scrapes the rest).
        var seriesFolders = new Dictionary<string, string>(StringComparer.Ordinal);
        var startIndex = 0;
        while (true)
        {
            var page = await FetchPageWithReauth<SeriesItem>(
                c, lib, "Series", "ProviderIds,ProductionYear", startIndex, PageSize, ct).ConfigureAwait(false);
            if (page.Items.Count == 0)
            {
                break;
            }

            foreach (var series in page.Items)
            {
                ct.ThrowIfCancellationRequested();
                var didWrite = false;
                try
                {
                    didWrite = WriteSeries(c, series, seriesFolders);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Emby Bridge: failed to write series {Name}", series.Name);
                }

                bump(didWrite);
            }

            startIndex += page.Items.Count;
            if (startIndex >= page.TotalRecordCount)
            {
                break;
            }

            await Task.Delay(PageDelayMs, ct).ConfigureAwait(false);
        }

        // Pass 2: episodes -> SxxEyy .strm in the right season folder.
        startIndex = 0;
        while (true)
        {
            var page = await FetchPageWithReauth<EpisodeItem>(
                c, lib, "Episode", string.Empty, startIndex, PageSize, ct).ConfigureAwait(false);
            if (page.Items.Count == 0)
            {
                break;
            }

            foreach (var episode in page.Items)
            {
                ct.ThrowIfCancellationRequested();
                var didWrite = false;
                try
                {
                    didWrite = await WriteEpisodeAsync(c, baseUrl, episode, seriesFolders, claimed, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Emby Bridge: failed to write episode {Name}", episode.Name);
                }

                bump(didWrite);
            }

            startIndex += page.Items.Count;
            if (startIndex >= page.TotalRecordCount)
            {
                break;
            }

            await Task.Delay(PageDelayMs, ct).ConfigureAwait(false);
        }
    }

    private bool WriteSeries(PluginConfiguration c, SeriesItem series, IDictionary<string, string> seriesFolders)
    {
        if (string.IsNullOrEmpty(series.Id) || string.IsNullOrWhiteSpace(series.Name))
        {
            return false;
        }

        var folderName = series.ProductionYear is > 0
            ? Sanitize($"{series.Name} ({series.ProductionYear})")
            : Sanitize(series.Name!);
        seriesFolders[series.Id!] = folderName;

        var dir = Path.Combine(c.SyncDirectory, ShowsFolder, folderName);
        var nfoPath = Path.Combine(dir, "tvshow.nfo");
        if (File.Exists(nfoPath))
        {
            return false; // incremental
        }

        Directory.CreateDirectory(dir);
        File.WriteAllText(nfoPath, BuildTvshowNfo(series));
        return true;
    }

    private async Task<bool> WriteEpisodeAsync(
        PluginConfiguration c, string baseUrl, EpisodeItem episode,
        IReadOnlyDictionary<string, string> seriesFolders, HashSet<string> claimed, CancellationToken ct)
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
        var seasonDir = Path.Combine(c.SyncDirectory, ShowsFolder, folderName!, $"Season {season:D2}");
        var strmName = $"{folderName} S{season:D2}E{episode.IndexNumber.Value:D2}.strm";
        return await WriteLinkAsync(
            Path.Combine(seasonDir, strmName), baseUrl, episode.Id!, claimed, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes a .strm file unless it already holds the right link. An outdated link (other
    /// base URL, or signed with an earlier secret) is replaced.
    /// </summary>
    private static async Task<bool> WriteLinkAsync(
        string path, string baseUrl, string itemId, HashSet<string> claimed, CancellationToken ct)
    {
        if (!claimed.Add(path))
        {
            return false;
        }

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

    // --------------------------------------------------------------- transport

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
        var page = await FetchPageWithReauth<CountProbe>(c, lib, includeTypes, string.Empty, 0, 0, ct).ConfigureAwait(false);
        return page.TotalRecordCount;
    }

    // ------------------------------------------------------------------- nfo

    private static string BuildMovieNfo(MovieItem m)
    {
        var movie = new XElement("movie", new XElement("title", m.Name));
        if (m.ProductionYear is > 0)
        {
            movie.Add(new XElement("year", m.ProductionYear));
        }

        if (!string.IsNullOrEmpty(m.Overview))
        {
            movie.Add(new XElement("plot", m.Overview));
        }

        if (m.CommunityRating is { } rating)
        {
            movie.Add(new XElement("rating", rating.ToString(CultureInfo.InvariantCulture)));
        }

        if (!string.IsNullOrEmpty(m.OfficialRating))
        {
            movie.Add(new XElement("mpaa", m.OfficialRating));
        }

        if (m.RunTimeTicks is { } ticks && ticks > 0)
        {
            movie.Add(new XElement("runtime", (int)TimeSpan.FromTicks(ticks).TotalMinutes));
        }

        foreach (var genre in m.Genres)
        {
            movie.Add(new XElement("genre", genre));
        }

        AddUniqueIds(movie, m.ProviderIds);
        return Serialize(movie);
    }

    private static string BuildTvshowNfo(SeriesItem s)
    {
        var tvshow = new XElement("tvshow", new XElement("title", s.Name));
        if (s.ProductionYear is > 0)
        {
            tvshow.Add(new XElement("year", s.ProductionYear));
        }

        AddUniqueIds(tvshow, s.ProviderIds);
        return Serialize(tvshow);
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
}
