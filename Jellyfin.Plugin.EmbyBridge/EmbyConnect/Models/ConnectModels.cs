using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.EmbyBridge.EmbyConnect.Models;

/// <summary>
/// Result of an Emby Connect authentication (password or PIN exchange).
/// The exact shape varies by endpoint/version, so this tolerates both the
/// documented <c>ConnectAccessToken</c>/<c>ConnectUserId</c> and the
/// <c>AccessToken</c>/<c>User.Id</c> shapes seen in the wild.
/// </summary>
public class ConnectAuthResult
{
    /// <summary>Gets or sets the token under the <c>AccessToken</c> key.</summary>
    [JsonPropertyName("AccessToken")]
    public string? AccessToken { get; set; }

    /// <summary>Gets or sets the token under the <c>ConnectAccessToken</c> key.</summary>
    [JsonPropertyName("ConnectAccessToken")]
    public string? ConnectAccessToken { get; set; }

    /// <summary>
    /// Gets or sets the user id under the <c>UserId</c> key. This is the shape the
    /// live <c>/service/pin/authenticate</c> returns: <c>{ "UserId", "AccessToken" }</c>.
    /// </summary>
    [JsonPropertyName("UserId")]
    public string? UserId { get; set; }

    /// <summary>Gets or sets the user id under the <c>ConnectUserId</c> key.</summary>
    [JsonPropertyName("ConnectUserId")]
    public string? ConnectUserId { get; set; }

    /// <summary>Gets or sets the nested user object (its <c>Id</c> is the user id).</summary>
    [JsonPropertyName("User")]
    public ConnectUser? User { get; set; }

    /// <summary>Resolves the Connect user token from whichever key is present.</summary>
    /// <returns>The token, or an empty string.</returns>
    public string ResolveToken() => FirstNonEmpty(ConnectAccessToken, AccessToken);

    /// <summary>Resolves the Connect user id from whichever key is present.</summary>
    /// <returns>The user id, or an empty string.</returns>
    public string ResolveUserId() => FirstNonEmpty(UserId, ConnectUserId, User?.Id);

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrEmpty(v))
            {
                return v!;
            }
        }

        return string.Empty;
    }
}

/// <summary>A nested Emby Connect user object.</summary>
public class ConnectUser
{
    /// <summary>Gets or sets the user id.</summary>
    [JsonPropertyName("Id")]
    public string? Id { get; set; }
}

/// <summary>A server linked to an Emby Connect account.</summary>
public class ConnectServer
{
    /// <summary>Gets or sets the Connect record id.</summary>
    [JsonPropertyName("Id")]
    public string? Id { get; set; }

    /// <summary>Gets or sets the server's system id.</summary>
    [JsonPropertyName("SystemId")]
    public string? SystemId { get; set; }

    /// <summary>Gets or sets the server's display name.</summary>
    [JsonPropertyName("Name")]
    public string? Name { get; set; }

    /// <summary>Gets or sets the primary (WAN) URL.</summary>
    [JsonPropertyName("Url")]
    public string? Url { get; set; }

    /// <summary>Gets or sets the local (LAN) address.</summary>
    [JsonPropertyName("LocalAddress")]
    public string? LocalAddress { get; set; }

    /// <summary>Gets or sets the remote (WAN) address.</summary>
    [JsonPropertyName("RemoteAddress")]
    public string? RemoteAddress { get; set; }

    /// <summary>Gets or sets the per-server Connect access key used for the exchange.</summary>
    [JsonPropertyName("AccessKey")]
    public string? AccessKey { get; set; }

    /// <summary>Chooses the best base URL for this server (prefers remote).</summary>
    /// <param name="preferRemote">Whether to prefer the WAN address.</param>
    /// <returns>A base URL with any trailing slash removed.</returns>
    public string ResolveUrl(bool preferRemote = true)
    {
        var candidates = preferRemote
            ? new[] { RemoteAddress, Url, LocalAddress }
            : new[] { LocalAddress, Url, RemoteAddress };
        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c))
            {
                return c!.TrimEnd('/');
            }
        }

        return string.Empty;
    }
}

/// <summary>Result of exchanging a Connect access key for a local server session.</summary>
public class ExchangeResult
{
    /// <summary>Gets or sets the local user id on the target server.</summary>
    [JsonPropertyName("LocalUserId")]
    public string? LocalUserId { get; set; }

    /// <summary>Gets or sets the local access token for the target server.</summary>
    [JsonPropertyName("AccessToken")]
    public string? AccessToken { get; set; }
}

/// <summary>
/// Result of a PIN create/poll. Field names are best-known and may need adjustment
/// once the live payloads are confirmed (see docs/PLAN.md gotchas).
/// </summary>
public class PinResult
{
    /// <summary>Gets or sets the PIN code the user types at emby.media/pin.</summary>
    [JsonPropertyName("Pin")]
    public string? Pin { get; set; }

    /// <summary>Gets or sets the device id bound to this PIN.</summary>
    [JsonPropertyName("DeviceId")]
    public string? DeviceId { get; set; }

    /// <summary>Gets or sets a value indicating whether the PIN has been confirmed.</summary>
    [JsonPropertyName("IsConfirmed")]
    public bool IsConfirmed { get; set; }

    /// <summary>Gets or sets a value indicating whether the PIN has expired.</summary>
    [JsonPropertyName("IsExpired")]
    public bool IsExpired { get; set; }

    /// <summary>
    /// Gets or sets the token the poll response carries once confirmed. Observed as
    /// <c>null</c> on create and the string <c>"none"</c> while unconfirmed; a real
    /// token is expected once <see cref="IsConfirmed"/> is true. Primary token
    /// retrieval is via <c>/service/pin/authenticate</c>; this is a fallback/signal.
    /// </summary>
    [JsonPropertyName("AccessToken")]
    public string? AccessToken { get; set; }
}

/// <summary>A library/view on the target server (from Users/{id}/Views).</summary>
public class ServerView
{
    /// <summary>Gets or sets the view id (used as ParentId when syncing).</summary>
    [JsonPropertyName("Id")]
    public string? Id { get; set; }

    /// <summary>Gets or sets the view name.</summary>
    [JsonPropertyName("Name")]
    public string? Name { get; set; }

    /// <summary>Gets or sets the collection type (movies, tvshows, …).</summary>
    [JsonPropertyName("CollectionType")]
    public string? CollectionType { get; set; }
}

/// <summary>The details movies and series have in common.</summary>
public abstract class TitleItem
{
    /// <summary>Gets or sets the server item id.</summary>
    [JsonPropertyName("Id")]
    public string? Id { get; set; }

    /// <summary>Gets or sets the title.</summary>
    [JsonPropertyName("Name")]
    public string? Name { get; set; }

    /// <summary>Gets or sets the production year.</summary>
    [JsonPropertyName("ProductionYear")]
    public int? ProductionYear { get; set; }

    /// <summary>Gets or sets the plot/overview.</summary>
    [JsonPropertyName("Overview")]
    public string? Overview { get; set; }

    /// <summary>Gets or sets the genres.</summary>
    [JsonPropertyName("Genres")]
    public List<string> Genres { get; set; } = new();

    /// <summary>Gets or sets the external provider ids (Imdb, Tmdb, Tvdb, …).</summary>
    [JsonPropertyName("ProviderIds")]
    public Dictionary<string, string> ProviderIds { get; set; } = new();

    /// <summary>Gets or sets the community rating.</summary>
    [JsonPropertyName("CommunityRating")]
    public double? CommunityRating { get; set; }

    /// <summary>Gets or sets the official (content) rating.</summary>
    [JsonPropertyName("OfficialRating")]
    public string? OfficialRating { get; set; }

    /// <summary>Gets or sets the image tags (presence of "Primary" means a poster exists).</summary>
    [JsonPropertyName("ImageTags")]
    public Dictionary<string, string> ImageTags { get; set; } = new();

    /// <summary>Gets or sets the backdrop image tags (non-empty means a fanart exists).</summary>
    [JsonPropertyName("BackdropImageTags")]
    public List<string> BackdropImageTags { get; set; } = new();
}

/// <summary>A movie, with the fields the sync uses.</summary>
public class MovieItem : TitleItem
{
    /// <summary>Gets or sets the runtime in ticks (100ns units).</summary>
    [JsonPropertyName("RunTimeTicks")]
    public long? RunTimeTicks { get; set; }
}

/// <summary>A series, with the fields the sync uses.</summary>
public class SeriesItem : TitleItem
{
}

/// <summary>An episode item from Users/{id}/Items (IncludeItemTypes=Episode).</summary>
public class EpisodeItem
{
    /// <summary>Gets or sets the episode id (used for the stream relay URL).</summary>
    [JsonPropertyName("Id")]
    public string? Id { get; set; }

    /// <summary>Gets or sets the episode title.</summary>
    [JsonPropertyName("Name")]
    public string? Name { get; set; }

    /// <summary>Gets or sets the parent series id.</summary>
    [JsonPropertyName("SeriesId")]
    public string? SeriesId { get; set; }

    /// <summary>Gets or sets the parent series name.</summary>
    [JsonPropertyName("SeriesName")]
    public string? SeriesName { get; set; }

    /// <summary>Gets or sets the season number (ParentIndexNumber).</summary>
    [JsonPropertyName("ParentIndexNumber")]
    public int? ParentIndexNumber { get; set; }

    /// <summary>Gets or sets the episode number within the season (IndexNumber).</summary>
    [JsonPropertyName("IndexNumber")]
    public int? IndexNumber { get; set; }

    /// <summary>Gets or sets the plot summary.</summary>
    [JsonPropertyName("Overview")]
    public string? Overview { get; set; }

    /// <summary>Gets or sets the first air date.</summary>
    [JsonPropertyName("PremiereDate")]
    public DateTime? PremiereDate { get; set; }
}

/// <summary>An audiobook file, or the album that stands for a whole book. Emby lists audiobooks the way it lists music.</summary>
public class AudioItem : MovieItem
{
    /// <summary>Gets or sets the title of the book.</summary>
    [JsonPropertyName("Album")]
    public string? Album { get; set; }

    /// <summary>Gets or sets the id of the book.</summary>
    [JsonPropertyName("AlbumId")]
    public string? AlbumId { get; set; }

    /// <summary>Gets or sets the authors.</summary>
    [JsonPropertyName("AlbumArtists")]
    public List<NamedItem>? AlbumArtists { get; set; }

    /// <summary>Gets or sets the performers: the authors again, or the narrators.</summary>
    [JsonPropertyName("Artists")]
    public List<string>? Artists { get; set; }

    /// <summary>Gets or sets the composers, where audiobook tools put the narrators.</summary>
    [JsonPropertyName("Composers")]
    public List<NamedItem>? Composers { get; set; }

    /// <summary>Gets or sets the disc number.</summary>
    [JsonPropertyName("ParentIndexNumber")]
    public int? ParentIndexNumber { get; set; }

    /// <summary>Gets or sets the track number.</summary>
    [JsonPropertyName("IndexNumber")]
    public int? IndexNumber { get; set; }

    /// <summary>Gets or sets the chapters within the file.</summary>
    [JsonPropertyName("Chapters")]
    public List<EmbyChapter>? Chapters { get; set; }
}

/// <summary>A person, as Emby mentions one in other items.</summary>
public class NamedItem
{
    /// <summary>Gets or sets the name.</summary>
    [JsonPropertyName("Name")]
    public string? Name { get; set; }
}

/// <summary>A paged items envelope (from Users/{id}/Items and Users/{id}/Views).</summary>
/// <typeparam name="T">The item type.</typeparam>
public class ItemsResult<T>
{
    /// <summary>Gets or sets the page of items.</summary>
    [JsonPropertyName("Items")]
    public List<T> Items { get; set; } = new();

    /// <summary>Gets or sets the total record count across all pages.</summary>
    [JsonPropertyName("TotalRecordCount")]
    public int TotalRecordCount { get; set; }
}
