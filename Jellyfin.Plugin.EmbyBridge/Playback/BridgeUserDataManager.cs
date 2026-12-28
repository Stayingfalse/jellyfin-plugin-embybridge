using System;
using System.Collections.Generic;
using System.Threading;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.EmbyBridge.Playback;

/// <summary>
/// Wraps Jellyfin's user data manager, so that watching a notice changes neither the watched
/// status nor the resume position of the title it stands in for.
/// </summary>
public sealed class BridgeUserDataManager : IUserDataManager, IDisposable
{
    private readonly IUserDataManager _inner;
    private readonly PlaybackNotices _notices;

    /// <summary>
    /// Initializes a new instance of the <see cref="BridgeUserDataManager"/> class.
    /// </summary>
    /// <param name="inner">Jellyfin's own manager.</param>
    /// <param name="notices">Who is being shown a notice.</param>
    public BridgeUserDataManager(IUserDataManager inner, PlaybackNotices notices)
    {
        _inner = inner;
        _notices = notices;
    }

    /// <inheritdoc />
    public event EventHandler<UserDataSaveEventArgs>? UserDataSaved
    {
        add => _inner.UserDataSaved += value;
        remove => _inner.UserDataSaved -= value;
    }

    /// <inheritdoc />
    public void SaveUserData(User user, BaseItem item, UserItemData userData, UserDataSaveReason reason, CancellationToken cancellationToken)
    {
        if (reason is UserDataSaveReason.PlaybackStart or UserDataSaveReason.PlaybackProgress or UserDataSaveReason.PlaybackFinished
            && _notices.IsShowing(item.Id, user.Id))
        {
            return;
        }

        _inner.SaveUserData(user, item, userData, reason, cancellationToken);
    }

    /// <inheritdoc />
    public UserItemData? GetUserData(User user, BaseItem item)
    {
        var data = _inner.GetUserData(user, item);
        if (data is null || !_notices.IsShowing(item.Id, user.Id))
        {
            return data;
        }

        // Playback reports change the object they get, which is Jellyfin's cached one.
        return new UserItemData
        {
            Key = data.Key,
            Rating = data.Rating,
            PlaybackPositionTicks = data.PlaybackPositionTicks,
            PlayCount = data.PlayCount,
            IsFavorite = data.IsFavorite,
            LastPlayedDate = data.LastPlayedDate,
            Played = data.Played,
            AudioStreamIndex = data.AudioStreamIndex,
            SubtitleStreamIndex = data.SubtitleStreamIndex
        };
    }

    /// <inheritdoc />
    public void SaveUserData(User user, BaseItem item, UpdateUserItemDataDto userDataDto, UserDataSaveReason reason)
        => _inner.SaveUserData(user, item, userDataDto, reason);

    /// <inheritdoc />
    public UserItemDataDto? GetUserDataDto(BaseItem item, User user) => _inner.GetUserDataDto(item, user);

    /// <inheritdoc />
    public Dictionary<Guid, UserItemData> GetUserDataBatch(IReadOnlyList<BaseItem> items, User user)
        => _inner.GetUserDataBatch(items, user);

    /// <inheritdoc />
    public VersionResumeData? GetResumeUserData(User user, BaseItem item) => _inner.GetResumeUserData(user, item);

    /// <inheritdoc />
    public IReadOnlyDictionary<Guid, VersionResumeData> GetResumeUserDataBatch(IReadOnlyList<BaseItem> items, User user)
        => _inner.GetResumeUserDataBatch(items, user);

    /// <inheritdoc />
    public UserItemDataDto? GetUserDataDto(BaseItem item, BaseItemDto? itemDto, User user, DtoOptions options)
        => _inner.GetUserDataDto(item, itemDto, user, options);

    /// <inheritdoc />
    public bool UpdatePlayState(BaseItem item, UserItemData data, long? reportedPositionTicks)
        => _inner.UpdatePlayState(item, data, reportedPositionTicks);

    /// <inheritdoc />
    public void ResetPlaybackStreamSelections(User user, BaseItem item)
    {
        if (!_notices.IsShowing(item.Id, user.Id))
        {
            _inner.ResetPlaybackStreamSelections(user, item);
        }
    }

    /// <inheritdoc />
    public void Dispose() => (_inner as IDisposable)?.Dispose();
}
