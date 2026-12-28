using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.EmbyBridge.Playback;

/// <summary>
/// Wraps Jellyfin's subtitle encoder. To show a track inside a video, Jellyfin reads the whole
/// video first; for bridged titles Emby supplies the track. Jellyfin's way remains the fallback.
/// </summary>
public sealed class BridgeSubtitleEncoder : ISubtitleEncoder, IDisposable
{
    private readonly ISubtitleEncoder _inner;
    private readonly PlaybackDetails _details;

    /// <summary>
    /// Initializes a new instance of the <see cref="BridgeSubtitleEncoder"/> class.
    /// </summary>
    /// <param name="inner">Jellyfin's own encoder.</param>
    /// <param name="details">The details from Emby.</param>
    public BridgeSubtitleEncoder(ISubtitleEncoder inner, PlaybackDetails details)
    {
        _inner = inner;
        _details = details;
    }

    private static bool Enabled => Plugin.Instance!.Configuration.UseEmbyFileDetails;

    /// <inheritdoc />
    public async Task<Stream> GetSubtitles(
        BaseItem item,
        string mediaSourceId,
        int subtitleStreamIndex,
        string outputFormat,
        long startTimeTicks,
        long endTimeTicks,
        bool preserveOriginalTimestamps,
        CancellationToken cancellationToken)
    {
        // The source is another item when a title has several versions.
        var sourceItem = Guid.TryParse(mediaSourceId, out var id) && item is not null && !id.Equals(item.Id)
            ? BaseItem.LibraryManager.GetItemById(id)
            : item;
        if (Enabled && PlaybackDetails.GetEmbyId(sourceItem) is { } embyId)
        {
            var stream = BaseItem.MediaSourceManager.GetMediaStreams(sourceItem!.Id)
                .FirstOrDefault(s => s.Type == MediaStreamType.Subtitle && s.Index == subtitleStreamIndex);
            if (stream is { IsExternal: false, IsTextSubtitleStream: true }
                && await _details.GetSubtitleAsync(embyId, stream.Index, stream.Codec, cancellationToken).ConfigureAwait(false) is { } path)
            {
                BridgeMediaSourceManager.UseSubtitleFile(mediaSourceId, subtitleStreamIndex, path);
            }
        }

        return await _inner.GetSubtitles(
            item!, mediaSourceId, subtitleStreamIndex, outputFormat, startTimeTicks, endTimeTicks, preserveOriginalTimestamps, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<string> GetSubtitleFilePath(
        MediaStream subtitleStream, MediaSourceInfo mediaSource, CancellationToken cancellationToken)
    {
        if (Enabled
            && subtitleStream is { IsExternal: false, IsTextSubtitleStream: true }
            && StreamLink.TryGetItemId(mediaSource.Path) is { } embyId
            && await _details.GetSubtitleAsync(embyId, subtitleStream.Index, subtitleStream.Codec, cancellationToken).ConfigureAwait(false) is { } path)
        {
            return path;
        }

        return await _inner.GetSubtitleFilePath(subtitleStream, mediaSource, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<string> GetSubtitleFileCharacterSet(
        MediaStream subtitleStream, string language, MediaSourceInfo mediaSource, CancellationToken cancellationToken)
        => _inner.GetSubtitleFileCharacterSet(subtitleStream, language, mediaSource, cancellationToken);

    /// <inheritdoc />
    public Task ExtractAllExtractableSubtitles(MediaSourceInfo mediaSource, CancellationToken cancellationToken)
        => _inner.ExtractAllExtractableSubtitles(mediaSource, cancellationToken);

    /// <inheritdoc />
    public void Dispose() => (_inner as IDisposable)?.Dispose();
}
