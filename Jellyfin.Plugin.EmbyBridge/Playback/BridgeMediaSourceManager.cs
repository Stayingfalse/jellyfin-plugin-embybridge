using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.EmbyBridge.Playback;

/// <summary>
/// Wraps Jellyfin's media source manager. Jellyfin inspects a .strm video over the network on
/// every play; for bridged titles the details come from Emby instead. Everything else is passed on.
/// </summary>
public sealed class BridgeMediaSourceManager : IMediaSourceManager, IDisposable
{
    private static readonly AsyncLocal<SubtitleOverride?> Override = new();

    private readonly IMediaSourceManager _inner;
    private readonly PlaybackDetails _details;
    private readonly PlaybackNotices _notices;

    /// <summary>
    /// Initializes a new instance of the <see cref="BridgeMediaSourceManager"/> class.
    /// </summary>
    /// <param name="inner">Jellyfin's own manager.</param>
    /// <param name="details">The details from Emby.</param>
    /// <param name="notices">The videos for titles that cannot play.</param>
    public BridgeMediaSourceManager(IMediaSourceManager inner, PlaybackDetails details, PlaybackNotices notices)
    {
        _notices = notices;
        _inner = inner;
        _details = details;
    }

    /// <summary>
    /// Within the current call chain, presents one subtitle stream as a local file, so that
    /// Jellyfin's own subtitle code reads (and converts) that instead of extracting it.
    /// </summary>
    /// <param name="sourceId">The media source.</param>
    /// <param name="index">The subtitle stream.</param>
    /// <param name="path">The local file.</param>
    internal static void UseSubtitleFile(string sourceId, int index, string path)
        => Override.Value = new SubtitleOverride(sourceId, index, path);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MediaSourceInfo>> GetPlaybackMediaSources(
        BaseItem item, User user, bool allowMediaProbe, bool enablePathSubstitution, CancellationToken cancellationToken)
    {
        var embyId = PlaybackDetails.GetEmbyId(item);
        if (embyId is null)
        {
            if (allowMediaProbe && user is not null && PlaybackDetails.HasDeadLink(item))
            {
                _notices.Show(item.Id, user.Id, PlaybackFault.Login);
                return await GetNoticeAsync(item, PlaybackFault.Login, cancellationToken).ConfigureAwait(false);
            }

            if (user is null && _notices.ForCurrentDevice(item.Id) is { } shown)
            {
                return await GetNoticeAsync(item, shown, cancellationToken).ConfigureAwait(false);
            }

            return await _inner.GetPlaybackMediaSources(item, user, allowMediaProbe, enablePathSubstitution, cancellationToken)
                .ConfigureAwait(false);
        }

        var config = Plugin.Instance!.Configuration;
        if (user is null && _notices.ForCurrentDevice(item.Id) is { } notice)
        {
            return await GetNoticeAsync(item, notice, cancellationToken).ConfigureAwait(false);
        }

        if (allowMediaProbe)
        {
            // Players ask with a user when someone presses play; the server's own helpers do not.
            var (ready, fault) = await _details.EnsureAsync(item, embyId, user is not null, cancellationToken).ConfigureAwait(false);
            if (user is not null)
            {
                if (fault is not null && item is Video) // the messages are videos
                {
                    _notices.Show(item.Id, user.Id, fault.Value);
                    return await GetNoticeAsync(item, fault.Value, cancellationToken).ConfigureAwait(false);
                }

                _notices.Clear(item.Id, user.Id);
            }

            allowMediaProbe = !ready;
        }

        var sources = await _inner.GetPlaybackMediaSources(item, user, allowMediaProbe, enablePathSubstitution, cancellationToken)
            .ConfigureAwait(false);

        if (item is AudioBook && PlaybackDetails.GetLink(item) is { } link)
        {
            // Jellyfin follows links for videos only. Players keep asking Jellyfin for the sound, and
            // only the server gets to see the link.
            foreach (var source in user is null ? sources : [])
            {
                source.Path = await _details.ToInternalAsync(link, cancellationToken).ConfigureAwait(false);
                source.Protocol = MediaProtocol.Http;
            }

            return sources;
        }

        foreach (var source in sources)
        {
            var sourceEmbyId = StreamLink.TryGetItemId(source.Path);
            if (sourceEmbyId is null)
            {
                continue;
            }

            if (user is null)
            {
                await PrepareForServerAsync(source, sourceEmbyId, config.UseEmbyFileDetails, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                PrepareForPlayer(source, sourceEmbyId, config);
            }
        }

        return sources;
    }

    private async Task<IReadOnlyList<MediaSourceInfo>> GetNoticeAsync(
        BaseItem item, PlaybackFault fault, CancellationToken cancellationToken)
    {
        // Under the ids of the title's own versions: players ask for the one they already know.
        var result = new List<MediaSourceInfo>();
        foreach (var source in _inner.GetStaticMediaSources(item, false))
        {
            result.Add(await _notices.GetSourceAsync(source.Id, fault, cancellationToken).ConfigureAwait(false));
        }

        return result;
    }

    // Without a user, the caller is the server itself: ffmpeg, the subtitle code or a direct relay.
    private async Task PrepareForServerAsync(
        MediaSourceInfo source, string embyId, bool useEmbyDetails, CancellationToken cancellationToken)
    {
        source.Path = await _details.ToInternalAsync(source.Path, cancellationToken).ConfigureAwait(false);

        if (useEmbyDetails && source.MediaStreams.Any(s => s.IsExternal && s.Type == MediaStreamType.Subtitle))
        {
            await _details.EnsureExternalSubtitlesAsync(embyId, cancellationToken).ConfigureAwait(false);
        }

        if (Override.Value is { } o && string.Equals(o.SourceId, source.Id, StringComparison.OrdinalIgnoreCase))
        {
            var stream = source.MediaStreams.FirstOrDefault(s => s.Type == MediaStreamType.Subtitle && s.Index == o.Index);
            if (stream is not null)
            {
                stream.IsExternal = true;
                stream.Path = o.Path;
            }
        }
    }

    private void PrepareForPlayer(MediaSourceInfo source, string embyId, Configuration.PluginConfiguration config)
    {
        if (config.PreferCompatibleAudio)
        {
            AudioChooser.PreferCompatible(source);
        }

        // Fetch the subtitles that will be shown while the player is still getting ready.
        var subtitle = source.DefaultSubtitleStreamIndex is >= 0
            ? source.MediaStreams.FirstOrDefault(s => s.Type == MediaStreamType.Subtitle && s.Index == source.DefaultSubtitleStreamIndex)
            : null;
        if (config.UseEmbyFileDetails && subtitle is { IsExternal: false, IsTextSubtitleStream: true })
        {
            _ = _details.GetSubtitleAsync(embyId, subtitle.Index, subtitle.Codec, CancellationToken.None);
        }
    }

    // ------------------------------------------------------------ passed on

    /// <inheritdoc />
    public void AddParts(IEnumerable<IMediaSourceProvider> providers) => _inner.AddParts(providers);

    /// <inheritdoc />
    public IReadOnlyList<MediaStream> GetMediaStreams(Guid itemId) => _inner.GetMediaStreams(itemId);

    /// <inheritdoc />
    public IReadOnlyList<MediaStream> GetMediaStreams(MediaStreamQuery query) => _inner.GetMediaStreams(query);

    /// <inheritdoc />
    public IReadOnlyList<MediaAttachment> GetMediaAttachments(Guid itemId) => _inner.GetMediaAttachments(itemId);

    /// <inheritdoc />
    public IReadOnlyList<MediaAttachment> GetMediaAttachments(MediaAttachmentQuery query) => _inner.GetMediaAttachments(query);

    /// <inheritdoc />
    public IReadOnlyList<MediaSourceInfo> GetStaticMediaSources(BaseItem item, bool enablePathSubstitution, User? user = null)
        => _inner.GetStaticMediaSources(item, enablePathSubstitution, user!);

    /// <inheritdoc />
    public Task<MediaSourceInfo> GetMediaSource(
        BaseItem item, string mediaSourceId, string liveStreamId, bool enablePathSubstitution, CancellationToken cancellationToken)
        => _inner.GetMediaSource(item, mediaSourceId, liveStreamId, enablePathSubstitution, cancellationToken);

    /// <inheritdoc />
    public Task<LiveStreamResponse> OpenLiveStream(LiveStreamRequest request, CancellationToken cancellationToken)
        => _inner.OpenLiveStream(request, cancellationToken);

    /// <inheritdoc />
    public Task<Tuple<LiveStreamResponse, IDirectStreamProvider>> OpenLiveStreamInternal(
        LiveStreamRequest request, CancellationToken cancellationToken)
        => _inner.OpenLiveStreamInternal(request, cancellationToken);

    /// <inheritdoc />
    public Task<MediaSourceInfo> GetLiveStream(string id, CancellationToken cancellationToken)
        => _inner.GetLiveStream(id, cancellationToken);

    /// <inheritdoc />
    public Task<Tuple<MediaSourceInfo, IDirectStreamProvider>> GetLiveStreamWithDirectStreamProvider(
        string id, CancellationToken cancellationToken)
        => _inner.GetLiveStreamWithDirectStreamProvider(id, cancellationToken);

    /// <inheritdoc />
    public ILiveStream GetLiveStreamInfo(string id) => _inner.GetLiveStreamInfo(id);

    /// <inheritdoc />
    public ILiveStream GetLiveStreamInfoByUniqueId(string uniqueId) => _inner.GetLiveStreamInfoByUniqueId(uniqueId);

    /// <inheritdoc />
    public Task<IReadOnlyList<MediaSourceInfo>> GetRecordingStreamMediaSources(
        ActiveRecordingInfo info, CancellationToken cancellationToken)
        => _inner.GetRecordingStreamMediaSources(info, cancellationToken);

    /// <inheritdoc />
    public Task CloseLiveStream(string id) => _inner.CloseLiveStream(id);

    /// <inheritdoc />
    public Task<MediaSourceInfo> GetLiveStreamMediaInfo(string id, CancellationToken cancellationToken)
        => _inner.GetLiveStreamMediaInfo(id, cancellationToken);

    /// <inheritdoc />
    public bool SupportsDirectStream(string path, MediaProtocol protocol) => _inner.SupportsDirectStream(path, protocol);

    /// <inheritdoc />
    public MediaProtocol GetPathProtocol(string path) => _inner.GetPathProtocol(path);

    /// <inheritdoc />
    public void SetDefaultAudioAndSubtitleStreamIndices(BaseItem item, MediaSourceInfo source, User user)
        => _inner.SetDefaultAudioAndSubtitleStreamIndices(item, source, user);

    /// <inheritdoc />
    public Task AddMediaInfoWithProbe(
        MediaSourceInfo mediaSource, bool isAudio, string cacheKey, bool addProbeDelay, bool isLiveStream, CancellationToken cancellationToken)
        => _inner.AddMediaInfoWithProbe(mediaSource, isAudio, cacheKey, addProbeDelay, isLiveStream, cancellationToken);

    /// <inheritdoc />
    public void Dispose() => (_inner as IDisposable)?.Dispose();

    private sealed record SubtitleOverride(string SourceId, int Index, string Path);
}
