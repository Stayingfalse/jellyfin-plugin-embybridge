using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.EmbyBridge.EmbyConnect;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EmbyBridge.Playback;

/// <summary>
/// Gets what Jellyfin needs for playing a bridged title from Emby: the file's details (instead
/// of inspecting the video over the network) and its subtitles (instead of reading the whole video).
/// </summary>
public sealed class PlaybackDetails : IDisposable
{
    private static readonly TimeSpan DetailsLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan DetailsTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan SubtitleTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan SubtitleLifetime = TimeSpan.FromDays(30);

    private readonly ConnectClient _connect;
    private readonly EmbySession _session;
    private readonly IMediaStreamRepository _streams;
    private readonly IServerApplicationHost _host;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<PlaybackDetails> _logger;
    private readonly string _subtitleDirectory;
    private readonly Dictionary<string, (DateTime Expires, Task<Details> Task)> _details = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _downloads = new();
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private readonly SemaphoreSlim _internalLock = new(1, 1);
    private string? _internalBaseUrl;
    private DateTime _internalCheckedUntil;
    private DateTime _nextCleanup;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackDetails"/> class.
    /// </summary>
    /// <param name="connect">The Emby client.</param>
    /// <param name="session">Renews the Emby session when its token is rejected.</param>
    /// <param name="streams">Jellyfin's store of stream details.</param>
    /// <param name="host">The server, for its own address.</param>
    /// <param name="paths">The server's folders.</param>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="logger">The logger.</param>
    public PlaybackDetails(
        ConnectClient connect,
        EmbySession session,
        IMediaStreamRepository streams,
        IServerApplicationHost host,
        IApplicationPaths paths,
        IHttpClientFactory httpClientFactory,
        ILogger<PlaybackDetails> logger)
    {
        _connect = connect;
        _session = session;
        _streams = streams;
        _host = host;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _subtitleDirectory = Path.Combine(paths.CachePath, "embybridge", "subtitles");
    }

    /// <summary>Gets the Emby id of a library item, or null when the plugin did not create it.</summary>
    /// <param name="item">The Jellyfin item.</param>
    /// <returns>The Emby item id.</returns>
    public static string? GetEmbyId(BaseItem? item)
        => item is Video { IsShortcut: true } video ? StreamLink.TryGetItemId(video.ShortcutPath) : null;

    // ------------------------------------------------------------ file details

    /// <summary>Stores the file's current details from Emby on the Jellyfin item.</summary>
    /// <param name="video">The Jellyfin item.</param>
    /// <param name="embyId">Its Emby id.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>True when the item has usable details; false when Jellyfin should inspect the file.</returns>
    public async Task<bool> EnsureAsync(Video video, string embyId, CancellationToken cancellationToken)
    {
        try
        {
            var details = await GetAsync(embyId).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (details.InspectReason is not null)
            {
                _logger.LogInformation(
                    "Emby Bridge: letting Jellyfin inspect \"{Name}\": {Reason}", video.Name, details.InspectReason);
                return false;
            }

            await SaveAsync(video, details, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Emby Bridge: no file details from Emby for \"{Name}\": {Message}", video.Name, ex.Message);

            // Inspecting would go through the same server, so earlier details are the better bet.
            return _streams.GetMediaStreams(new MediaStreamQuery { ItemId = video.Id })
                .Any(s => s.Type == MediaStreamType.Video);
        }
    }

    private Task<Details> GetAsync(string embyId)
    {
        // One request per title, however many players and helpers ask at the same moment.
        lock (_details)
        {
            var now = DateTime.UtcNow;
            if (_details.TryGetValue(embyId, out var known) && known.Expires > now && !known.Task.IsFaulted && !known.Task.IsCanceled)
            {
                return known.Task;
            }

            if (_details.Count > 500)
            {
                foreach (var (key, value) in _details.ToList())
                {
                    if (value.Expires <= now)
                    {
                        _details.Remove(key);
                    }
                }
            }

            var task = FetchAsync(embyId);
            _details[embyId] = (now + DetailsLifetime, task);
            return task;
        }
    }

    private async Task<Details> FetchAsync(string embyId)
    {
        using var timeout = new CancellationTokenSource(DetailsTimeout);
        var item = await WithRenewalAsync(
            (c, token) => _connect.GetPlayableItemAsync(c.ServerUrl, c.LocalUserId, token, embyId, c.DeviceId, timeout.Token),
            timeout.Token).ConfigureAwait(false);

        var external = new List<(string Path, int Index, string Extension)>();
        var sourceId = item.MediaSources.Count > 0 ? item.MediaSources[0].Id ?? string.Empty : string.Empty;
        var reason = StreamMapper.TryMap(
            item,
            (index, extension) =>
            {
                var path = SubtitlePath(embyId, sourceId, index, extension);
                external.Add((path, index, extension));
                return path;
            },
            out var streams);
        if (reason is not null)
        {
            return new Details(sourceId, reason, streams, external, null, null, null, null);
        }

        var source = item.MediaSources[0];
        return new Details(
            sourceId, null, streams, external, source.Container!.ToLowerInvariant(), source.Size, source.Bitrate, source.RunTimeTicks);
    }

    private async Task SaveAsync(Video video, Details details, CancellationToken cancellationToken)
    {
        await _saveLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = _streams.GetMediaStreams(new MediaStreamQuery { ItemId = video.Id });

            // Copies: the cached list is shared, and positions differ per item.
            var streams = details.Streams.ToList();

            // Subtitles someone added in Jellyfin itself stay.
            foreach (var own in existing.Where(s => s.IsExternal && !string.IsNullOrEmpty(s.Path) && !IsCached(s.Path)))
            {
                own.Index = streams.Count;
                streams.Add(own);
            }

            var bitrate = details.Bitrate is > 0 and <= int.MaxValue ? (int?)details.Bitrate : null;
            if (Fingerprint(existing) == Fingerprint(streams)
                && video.RunTimeTicks == details.RunTimeTicks
                && video.Size == details.Size
                && string.Equals(video.Container, details.Container, StringComparison.Ordinal))
            {
                return;
            }

            var picture = streams.First(s => s.Type == MediaStreamType.Video);
            video.Container = details.Container;
            video.Size = details.Size;
            video.TotalBitrate = bitrate;
            video.RunTimeTicks = details.RunTimeTicks;
            video.Width = picture.Width ?? 0;
            video.Height = picture.Height ?? 0;
            video.DefaultVideoStreamIndex = picture.Index;
            video.HasSubtitles = streams.Any(s => s.Type == MediaStreamType.Subtitle);
            _streams.SaveMediaStreams(video.Id, streams, cancellationToken);
            await video.UpdateToRepositoryAsync(ItemUpdateType.MetadataImport, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _saveLock.Release();
        }
    }

    private static string Fingerprint(IEnumerable<MediaStream> streams)
        => string.Join('|', streams.OrderBy(s => s.Index).Select(s =>
            $"{s.Index},{s.Type},{s.Codec},{s.CodecTag},{s.Language},{s.Title},{s.BitRate},{s.Width},{s.Channels},{s.IsDefault},{s.IsForced},{s.Path}"));

    // --------------------------------------------------------------- subtitles

    /// <summary>
    /// Gets a text subtitle track from Emby as a local file. Emby sits next to the video, so it
    /// can pull the track out without sending the whole file over the internet.
    /// </summary>
    /// <param name="embyId">The Emby item id.</param>
    /// <param name="index">The stream's index within the file.</param>
    /// <param name="codec">The subtitle codec.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The file, or null when Emby could not supply it.</returns>
    public async Task<string?> GetSubtitleAsync(string embyId, int index, string? codec, CancellationToken cancellationToken)
    {
        try
        {
            var details = await GetAsync(embyId).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (details.InspectReason is not null)
            {
                return null; // Jellyfin numbered the streams itself, so the index may mean another track
            }

            return await DownloadSubtitleAsync(embyId, details.SourceId, index, StreamMapper.SubtitleExtension(codec))
                .WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Emby Bridge: no subtitle {Index} from Emby for item {ItemId}: {Message}", index, embyId, ex.Message);
            return null;
        }
    }

    /// <summary>Makes sure the files of separate subtitle tracks exist before Jellyfin opens them.</summary>
    /// <param name="embyId">The Emby item id.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task EnsureExternalSubtitlesAsync(string embyId, CancellationToken cancellationToken)
    {
        try
        {
            var details = await GetAsync(embyId).WaitAsync(cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(details.External.Select(e => DownloadSubtitleAsync(embyId, details.SourceId, e.Index, e.Extension)))
                .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Emby Bridge: separate subtitles of item {ItemId} are incomplete: {Message}", embyId, ex.Message);
        }
    }

    private Task<string> DownloadSubtitleAsync(string embyId, string sourceId, int index, string extension)
    {
        var path = SubtitlePath(embyId, sourceId, index, extension);
        if (File.Exists(path) && File.GetLastWriteTimeUtc(path) > DateTime.UtcNow - SubtitleLifetime)
        {
            return Task.FromResult(path);
        }

        // Players ask for the same track several times at once; those requests share one download.
        return _downloads.GetOrAdd(path, _ => new Lazy<Task<string>>(async () =>
        {
            try
            {
                await Task.Yield(); // so the entry is in place before it can be removed again
                Directory.CreateDirectory(_subtitleDirectory);
                CleanUp();
                using var timeout = new CancellationTokenSource(SubtitleTimeout);
                var found = await WithRenewalAsync(
                    (c, token) => _connect.TryDownloadAsync(
                        $"{c.ServerUrl}/emby/Videos/{Uri.EscapeDataString(embyId)}/{Uri.EscapeDataString(sourceId)}/Subtitles/{index}/Stream.{extension}",
                        token,
                        c.DeviceId,
                        path,
                        timeout.Token),
                    timeout.Token).ConfigureAwait(false);
                return found ? path : throw new FileNotFoundException("Emby does not have this subtitle.");
            }
            finally
            {
                _downloads.TryRemove(path, out Lazy<Task<string>>? _);
            }
        })).Value;
    }

    private bool IsCached(string path) => path.StartsWith(_subtitleDirectory, StringComparison.Ordinal);

    private string SubtitlePath(string embyId, string sourceId, int index, string extension)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes($"{Plugin.Instance!.Configuration.ServerSystemId}\n{embyId}\n{sourceId}\n{index}"));
        return Path.Combine(_subtitleDirectory, Convert.ToHexStringLower(key)[..32] + "." + extension);
    }

    private void CleanUp()
    {
        if (_nextCleanup > DateTime.UtcNow)
        {
            return;
        }

        _nextCleanup = DateTime.UtcNow.AddDays(1);
        foreach (var file in new DirectoryInfo(_subtitleDirectory).EnumerateFiles())
        {
            if (file.LastWriteTimeUtc < DateTime.UtcNow - SubtitleLifetime)
            {
                file.Delete();
            }
        }
    }

    // -------------------------------------------------------- internal address

    /// <summary>
    /// Rewrites a stream link to this server's own address, for ffmpeg and other readers inside
    /// the server. Going out through the public address and back costs time on every request.
    /// </summary>
    /// <param name="link">The link.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The internal link, or the same link when the server does not answer internally.</returns>
    public async Task<string> ToInternalAsync(string link, CancellationToken cancellationToken)
    {
        var path = link.IndexOf(StreamLink.RoutePrefix, StringComparison.Ordinal);
        if (path < 0)
        {
            return link;
        }

        if (_internalCheckedUntil <= DateTime.UtcNow)
        {
            await _internalLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_internalCheckedUntil <= DateTime.UtcNow)
                {
                    await CheckInternalAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                _internalLock.Release();
            }
        }

        var baseUrl = _internalBaseUrl;
        return baseUrl is null ? link : string.Concat(baseUrl, link.AsSpan(path));
    }

    private async Task CheckInternalAsync()
    {
        var baseUrl = _host.GetLocalApiUrl("127.0.0.1", Uri.UriSchemeHttp, _host.HttpPort);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var response = await _httpClientFactory.CreateClient()
                .GetAsync(new Uri(baseUrl + "/System/Ping"), timeout.Token).ConfigureAwait(false);

            // A redirect means the server insists on HTTPS, which has no certificate for this address.
            var same = response.IsSuccessStatusCode
                && response.RequestMessage?.RequestUri is { Scheme: "http", Host: "127.0.0.1" };
            _internalBaseUrl = same ? baseUrl : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            _internalBaseUrl = null;
        }

        _internalCheckedUntil = _internalBaseUrl is null ? DateTime.UtcNow.AddMinutes(5) : DateTime.MaxValue;
        if (_internalBaseUrl is null)
        {
            _logger.LogInformation("Emby Bridge: {Url} does not answer; streams use the public address.", baseUrl);
        }
    }

    // ------------------------------------------------------------------ shared

    private async Task<T> WithRenewalAsync<T>(
        Func<Configuration.PluginConfiguration, string, Task<T>> call, CancellationToken cancellationToken)
    {
        var c = Plugin.Instance!.Configuration;
        if (!c.IsServerLinked)
        {
            throw new ConnectClient.ConnectException(HttpStatusCode.Unauthorized, "no server linked");
        }

        var token = c.AccessToken;
        try
        {
            return await call(c, token).ConfigureAwait(false);
        }
        catch (ConnectClient.ConnectException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            await _session.RenewAsync(token, cancellationToken).ConfigureAwait(false);
            return await call(c, c.AccessToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _saveLock.Dispose();
        _internalLock.Dispose();
    }

    private sealed record Details(
        string SourceId,
        string? InspectReason,
        IReadOnlyList<MediaStream> Streams,
        IReadOnlyList<(string Path, int Index, string Extension)> External,
        string? Container,
        long? Size,
        long? Bitrate,
        long? RunTimeTicks);
}
