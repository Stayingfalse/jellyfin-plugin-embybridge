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
/// Writes a playback-only catalogue (folder-per-movie: .strm + movie.nfo + artwork)
/// for the selected remote Emby libraries. Incremental: existing folders are skipped.
/// No media is downloaded.
/// </summary>
public class LibrarySyncTask : IScheduledTask
{
    private const int PageSize = 200;

    private readonly ConnectClient _connect;
    private readonly ILogger<LibrarySyncTask> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibrarySyncTask"/> class.
    /// </summary>
    /// <param name="connect">The Emby Connect client.</param>
    /// <param name="logger">The logger.</param>
    public LibrarySyncTask(ConnectClient connect, ILogger<LibrarySyncTask> logger)
    {
        _connect = connect;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Emby Bridge: Sync libraries";

    /// <inheritdoc />
    public string Key => "EmbyBridgeLibrarySync";

    /// <inheritdoc />
    public string Description => "Writes .strm/.nfo/artwork for the selected remote Emby libraries (playback-only; no media is downloaded).";

    /// <inheritdoc />
    public string Category => "Emby Bridge";

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfo.TriggerDaily,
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

        // Estimate total for progress reporting (one lightweight count per library).
        var total = 0;
        foreach (var lib in c.SelectedLibraryIds)
        {
            var head = await FetchPageWithReauth(c, lib, 0, 0, cancellationToken).ConfigureAwait(false);
            total += head.TotalRecordCount;
        }

        total = Math.Max(total, 1);
        int processed = 0, written = 0, skipped = 0;

        foreach (var lib in c.SelectedLibraryIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startIndex = 0;
            while (true)
            {
                var page = await FetchPageWithReauth(c, lib, startIndex, PageSize, cancellationToken).ConfigureAwait(false);
                if (page.Items.Count == 0)
                {
                    break;
                }

                foreach (var movie in page.Items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        if (await WriteMovieAsync(c, baseUrl, movie, cancellationToken).ConfigureAwait(false))
                        {
                            written++;
                        }
                        else
                        {
                            skipped++;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "Emby Bridge: failed to write {Name}", movie.Name);
                    }

                    processed++;
                    progress.Report(Math.Min(100.0, processed * 100.0 / total));
                }

                startIndex += page.Items.Count;
                if (startIndex >= page.TotalRecordCount)
                {
                    break;
                }
            }
        }

        progress.Report(100);
        _logger.LogInformation(
            "Emby Bridge sync complete: {Written} written, {Skipped} skipped, {Processed} processed.",
            written, skipped, processed);
    }

    private async Task<ItemsResult<MovieItem>> FetchPageWithReauth(
        PluginConfiguration c, string lib, int startIndex, int limit, CancellationToken ct)
    {
        try
        {
            return await _connect.GetMoviesPageAsync(
                c.ServerUrl, c.LocalUserId, c.AccessToken, lib, startIndex, limit, c.DeviceId, ct).ConfigureAwait(false);
        }
        catch (ConnectClient.ConnectException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            _logger.LogInformation("Emby Bridge: local token rejected (401); re-exchanging access key.");
            var exr = await _connect.ExchangeAsync(c.ServerUrl, c.ConnectUserId, c.AccessKey, c.DeviceId, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(exr.AccessToken) && !string.IsNullOrEmpty(exr.LocalUserId))
            {
                c.AccessToken = exr.AccessToken!;
                c.LocalUserId = exr.LocalUserId!;
                Plugin.Instance!.SaveConfiguration();
            }

            return await _connect.GetMoviesPageAsync(
                c.ServerUrl, c.LocalUserId, c.AccessToken, lib, startIndex, limit, c.DeviceId, ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> WriteMovieAsync(
        PluginConfiguration c, string baseUrl, MovieItem movie, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(movie.Id) || string.IsNullOrWhiteSpace(movie.Name))
        {
            return false;
        }

        var folderName = BuildFolderName(movie);
        var dir = Path.Combine(c.SyncDirectory, folderName);
        if (Directory.Exists(dir))
        {
            return false; // incremental: already catalogued
        }

        Directory.CreateDirectory(dir);

        var strmPath = Path.Combine(dir, folderName + ".strm");
        await File.WriteAllTextAsync(strmPath, $"{baseUrl}/EmbyBridge/Stream/{movie.Id}", ct).ConfigureAwait(false);

        var nfoPath = Path.Combine(dir, "movie.nfo");
        await File.WriteAllTextAsync(nfoPath, BuildNfo(movie), ct).ConfigureAwait(false);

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

    private static string BuildFolderName(MovieItem m)
    {
        var baseName = m.ProductionYear is > 0 ? $"{m.Name} ({m.ProductionYear})" : m.Name!;
        return Sanitize(baseName);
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

    private static string BuildNfo(MovieItem m)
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

        AddUniqueId(movie, m, "Imdb", "imdb", isDefault: true);
        AddUniqueId(movie, m, "Tmdb", "tmdb", isDefault: false);
        AddUniqueId(movie, m, "Tvdb", "tvdb", isDefault: false);

        var doc = new XDocument(new XDeclaration("1.0", "utf-8", "yes"), movie);
        return doc.Declaration + Environment.NewLine + doc;
    }

    private static void AddUniqueId(XElement movie, MovieItem m, string providerKey, string type, bool isDefault)
    {
        if (!m.ProviderIds.TryGetValue(providerKey, out var value) || string.IsNullOrEmpty(value))
        {
            return;
        }

        var element = new XElement("uniqueid", value, new XAttribute("type", type));
        if (isDefault)
        {
            element.Add(new XAttribute("default", "true"));
        }

        movie.Add(element);

        if (type == "imdb")
        {
            movie.Add(new XElement("id", value));
        }
    }
}
