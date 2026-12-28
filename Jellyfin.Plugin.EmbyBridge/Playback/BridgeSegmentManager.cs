using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.MediaSegments;

namespace Jellyfin.Plugin.EmbyBridge.Playback;

/// <summary>
/// Wraps Jellyfin's media segments, so that apps can offer to skip the intros and credits Emby
/// marked. They are looked up when a title is played: storing them would take a request for
/// every episode in the library.
/// </summary>
public sealed class BridgeSegmentManager : IMediaSegmentManager
{
    private readonly IMediaSegmentManager _inner;
    private readonly PlaybackDetails _details;
    private readonly PlaybackNotices _notices;

    /// <summary>
    /// Initializes a new instance of the <see cref="BridgeSegmentManager"/> class.
    /// </summary>
    /// <param name="inner">Jellyfin's own manager.</param>
    /// <param name="details">Asks Emby.</param>
    /// <param name="notices">Who is being shown a notice.</param>
    public BridgeSegmentManager(IMediaSegmentManager inner, PlaybackDetails details, PlaybackNotices notices)
    {
        _inner = inner;
        _details = details;
        _notices = notices;
    }

    /// <inheritdoc />
    public async Task<IEnumerable<MediaSegmentDto>> GetSegmentsAsync(
        BaseItem item, IEnumerable<MediaSegmentType>? typeFilter, LibraryOptions libraryOptions, bool filterByProvider = true)
    {
        var types = typeFilter?.ToList();
        if (PlaybackDetails.GetEmbyId(item) is not { } embyId)
        {
            return await _inner.GetSegmentsAsync(item, types, libraryOptions, filterByProvider).ConfigureAwait(false);
        }

        if (_notices.ForCurrentDevice(item.Id) is not null)
        {
            return [];
        }

        // Ones made in Jellyfin itself come first.
        var own = (await _inner.GetSegmentsAsync(item, types, libraryOptions, filterByProvider).ConfigureAwait(false)).ToList();
        var marked = await _details.GetSegmentsAsync(embyId).ConfigureAwait(false);
        return own.Concat(marked
            .Where(x => (types is null || types.Count == 0 || types.Contains(x.Type)) && own.TrueForAll(o => o.Type != x.Type))
            .Select(x => new MediaSegmentDto
            {
                Id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{item.Id:N}|{x.Type}|{x.Start}")).AsSpan(0, 16)),
                ItemId = item.Id,
                Type = x.Type,
                StartTicks = x.Start,
                EndTicks = x.End
            })).ToList();
    }

    // ------------------------------------------------------------ passed on

    /// <inheritdoc />
    public Task RunSegmentPluginProviders(BaseItem baseItem, LibraryOptions libraryOptions, bool forceOverwrite, CancellationToken cancellationToken)
        => _inner.RunSegmentPluginProviders(baseItem, libraryOptions, forceOverwrite, cancellationToken);

    /// <inheritdoc />
    public bool IsTypeSupported(BaseItem baseItem) => _inner.IsTypeSupported(baseItem);

    /// <inheritdoc />
    public Task<MediaSegmentDto> CreateSegmentAsync(MediaSegmentDto mediaSegment, string segmentProviderId)
        => _inner.CreateSegmentAsync(mediaSegment, segmentProviderId);

    /// <inheritdoc />
    public Task DeleteSegmentAsync(Guid segmentId) => _inner.DeleteSegmentAsync(segmentId);

    /// <inheritdoc />
    public Task DeleteSegmentsAsync(Guid itemId, CancellationToken cancellationToken) => _inner.DeleteSegmentsAsync(itemId, cancellationToken);

    /// <inheritdoc />
    public bool HasSegments(Guid itemId) => _inner.HasSegments(itemId);

    /// <inheritdoc />
    public IEnumerable<(string Name, string Id)> GetSupportedProviders(BaseItem item) => _inner.GetSupportedProviders(item);
}
