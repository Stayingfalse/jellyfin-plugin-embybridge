using System;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.EmbyBridge.Configuration;

/// <summary>
/// Plugin configuration. Persisted by Jellyfin as plaintext XML — do not treat
/// the token fields as securely stored; protect the configuration file via perms.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets a stable device id used across Emby Connect calls.</summary>
    public string DeviceId { get; set; } = string.Empty;

    // ---- Emby Connect account (set at sign-in) ----

    /// <summary>Gets or sets the Emby Connect user id.</summary>
    public string ConnectUserId { get; set; } = string.Empty;

    /// <summary>Gets or sets the Emby Connect user token (for /service/servers).</summary>
    public string ConnectUserToken { get; set; } = string.Empty;

    // ---- Selected target server (set at server selection) ----

    /// <summary>Gets or sets the selected server's system id.</summary>
    public string ServerSystemId { get; set; } = string.Empty;

    /// <summary>Gets or sets the selected server's display name.</summary>
    public string ServerName { get; set; } = string.Empty;

    /// <summary>Gets or sets the selected server's base URL (no trailing slash).</summary>
    public string ServerUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the per-server Emby Connect access key (persisted for re-exchange).</summary>
    public string AccessKey { get; set; } = string.Empty;

    // ---- Exchanged local server session (set at exchange, refreshed on 401) ----

    /// <summary>Gets or sets the local user id on the target server.</summary>
    public string LocalUserId { get; set; } = string.Empty;

    /// <summary>Gets or sets the exchanged local access token (X-Emby-Token for all server calls).</summary>
    public string AccessToken { get; set; } = string.Empty;

    // ---- Sync settings (v1 step 2) ----

    /// <summary>Gets or sets the remote library (view) ids selected for bridging.</summary>
    public string[] SelectedLibraryIds { get; set; } = Array.Empty<string>();

    /// <summary>Gets or sets the local directory where .strm/.nfo/artwork are written.</summary>
    public string SyncDirectory { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the base URL the generated .strm files point at (this Jellyfin
    /// server's reachable address). Defaults to http://localhost:8096 when empty.
    /// For client direct-play this should be an address the player can reach.
    /// </summary>
    public string StreamBaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the secret that signs the relay links in the .strm files. Created by
    /// the first sync and cleared on sign-out, which makes all existing links stop working.
    /// </summary>
    public string StreamSecret { get; set; } = string.Empty;

    // ---- Playback settings ----

    /// <summary>
    /// Gets or sets a value indicating whether file details and subtitles come from Emby. When
    /// off, Jellyfin inspects each video over the network before playing it.
    /// </summary>
    public bool UseEmbyFileDetails { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether an AAC or Dolby Digital track is preferred over
    /// a DTS or TrueHD one in the same language.
    /// </summary>
    public bool PreferCompatibleAudio { get; set; } = true;

    /// <summary>Gets a value indicating whether a usable local server session exists.</summary>
    public bool IsServerLinked =>
        !string.IsNullOrEmpty(ServerUrl)
        && !string.IsNullOrEmpty(AccessToken)
        && !string.IsNullOrEmpty(LocalUserId);
}
