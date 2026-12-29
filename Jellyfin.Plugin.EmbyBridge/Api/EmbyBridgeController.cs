using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.EmbyBridge.Configuration;
using Jellyfin.Plugin.EmbyBridge.EmbyConnect;
using Jellyfin.Plugin.EmbyBridge.EmbyConnect.Models;
using Jellyfin.Plugin.EmbyBridge.Playback;
using Jellyfin.Plugin.EmbyBridge.ScheduledTasks;
using Jellyfin.Plugin.EmbyBridge.Sync;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EmbyBridge.Api;

/// <summary>
/// Dashboard-facing endpoints that drive the Emby Connect sign-in from the plugin
/// config page. All Connect/server calls happen here (server-side), never in the
/// browser. Requires an elevated (admin) Jellyfin session.
/// </summary>
[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("EmbyBridge")]
[Produces(MediaTypeNames.Application.Json)]
public class EmbyBridgeController : ControllerBase
{
    // Not a 5xx: reverse proxies such as Easypanel's replace those with their own error
    // page, which hides the message from the config page.
    private const int UpstreamFailed = StatusCodes.Status422UnprocessableEntity;

    private readonly ConnectClient _connect;
    private readonly EmbySession _session;
    private readonly StreamRelay _relay;
    private readonly SyncStore _store;
    private readonly ITaskManager _tasks;
    private readonly ILogger<EmbyBridgeController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="EmbyBridgeController"/> class.
    /// </summary>
    /// <param name="connect">The Emby Connect client.</param>
    /// <param name="session">Renews the Emby session when its token is rejected.</param>
    /// <param name="relay">Passes videos on to players.</param>
    /// <param name="store">Holds the outcome of the last sync.</param>
    /// <param name="tasks">Jellyfin's scheduled tasks.</param>
    /// <param name="logger">The logger.</param>
    public EmbyBridgeController(
        ConnectClient connect,
        EmbySession session,
        StreamRelay relay,
        SyncStore store,
        ITaskManager tasks,
        ILogger<EmbyBridgeController> logger)
    {
        _connect = connect;
        _session = session;
        _relay = relay;
        _store = store;
        _tasks = tasks;
        _logger = logger;
    }

    private static PluginConfiguration Config => Plugin.Instance!.Configuration;

    private static void Save() => Plugin.Instance!.SaveConfiguration();

    // --------------------------------------------------------------- status

    /// <summary>Gets the current (sanitized) link status. No tokens are returned.</summary>
    /// <returns>The status.</returns>
    [HttpGet("Status")]
    public ActionResult<object> GetStatus()
    {
        var c = Config;
        return Ok(new
        {
            connectLinked = !string.IsNullOrEmpty(c.ConnectUserId) && !string.IsNullOrEmpty(c.ConnectUserToken),
            serverLinked = c.IsServerLinked,
            serverName = c.ServerName,
            serverUrl = c.ServerUrl,
            syncDirectory = c.SyncDirectory,
            streamBaseUrl = c.StreamBaseUrl,
            selectedLibraryIds = c.SelectedLibraryIds,
            useEmbyFileDetails = c.UseEmbyFileDetails,
            preferCompatibleAudio = c.PreferCompatibleAudio
        });
    }

    /// <summary>Gets whether Emby answers, and how the last sync went.</summary>
    /// <returns>The sync status.</returns>
    [HttpGet("Sync")]
    public async Task<ActionResult<object>> GetSync()
    {
        var c = Config;
        var state = _store.Load();
        var worker = _tasks.ScheduledTasks.FirstOrDefault(x => x.ScheduledTask is LibrarySyncTask);
        return Ok(new
        {
            embyAnswers = c.IsServerLinked && await _connect.IsEmbyAsync(c.ServerUrl, TimeSpan.FromSeconds(4)).ConfigureAwait(false),
            running = worker is not null && worker.State != TaskState.Idle,
            progress = worker?.CurrentProgress,
            lastFullCheck = state.LastFullCheck,
            waitingForJellyfin = state.PendingTitles.Count,
            lastRun = state.LastRun is not { } run ? null : new
            {
                started = run.Started,
                finished = run.Finished,
                full = run.Full,
                succeeded = run.Succeeded,
                message = run.Message,
                added = run.Added,
                updated = run.Updated,
                removed = run.Removed,
                heldBack = run.HeldBack,
                failed = run.Failed,
                images = run.Images,
                imagesFailed = run.ImagesFailed,
                addedNames = run.AddedNames
            }
        });
    }

    /// <summary>Starts a sync, unless one is running.</summary>
    /// <param name="request">What to do beyond the usual.</param>
    /// <returns>Whether it started.</returns>
    [HttpPost("Sync")]
    public ActionResult<object> StartSync([FromBody] StartSyncRequest request)
    {
        if (_tasks.ScheduledTasks.Any(x => x.ScheduledTask is LibrarySyncTask && x.State != TaskState.Idle))
        {
            return Conflict(new { error = "A sync is already running." });
        }

        _store.Ask(new SyncRequest(request?.Full == true, request?.AllowRemovals == true));
        _tasks.QueueIfNotRunning<LibrarySyncTask>();
        return Ok(new { started = true });
    }

    // ------------------------------------------------------- password sign-in

    /// <summary>Signs in with Emby Connect username/email + password.</summary>
    /// <param name="request">The credentials.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The linked servers.</returns>
    [HttpPost("Auth/Password")]
    public async Task<ActionResult<object>> AuthPassword(
        [FromBody] PasswordRequest request, CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.NameOrEmail) || string.IsNullOrEmpty(request.Password))
        {
            return BadRequest(new { error = "Username/email and password are required." });
        }

        var deviceId = EnsureDeviceId();
        try
        {
            var auth = await _connect.AuthenticatePasswordAsync(
                request.NameOrEmail, request.Password, deviceId, cancellationToken).ConfigureAwait(false);
            return await StoreConnectAndListServers(auth, cancellationToken).ConfigureAwait(false);
        }
        catch (ConnectClient.ConnectException ex)
        {
            _logger.LogWarning(ex, "Password sign-in failed");
            return StatusCode(UpstreamFailed, new { error = $"Emby Connect sign-in failed ({(int)ex.StatusCode})." });
        }
    }

    // ------------------------------------------------------------ pin sign-in

    /// <summary>Starts the PIN sign-in flow and returns the code to display.</summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The PIN and device id.</returns>
    [HttpPost("Auth/Pin/Start")]
    public async Task<ActionResult<object>> PinStart(CancellationToken cancellationToken)
    {
        var deviceId = EnsureDeviceId();
        try
        {
            var pin = await _connect.CreatePinAsync(deviceId, cancellationToken).ConfigureAwait(false);
            return Ok(new { pin = pin.Pin, deviceId, confirmUrl = "https://emby.media/pin" });
        }
        catch (ConnectClient.ConnectException ex)
        {
            _logger.LogWarning(ex, "PIN create failed");
            return StatusCode(UpstreamFailed, new { error = $"Could not create a PIN ({(int)ex.StatusCode}). Use the password option below." });
        }
    }

    /// <summary>Polls PIN confirmation; on success, lists the linked servers.</summary>
    /// <param name="pin">The PIN code.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>Confirmation state and, once confirmed, the servers.</returns>
    [HttpGet("Auth/Pin/Poll")]
    public async Task<ActionResult<object>> PinPoll([FromQuery] string pin, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(pin))
        {
            return BadRequest(new { error = "pin is required." });
        }

        var deviceId = EnsureDeviceId();
        try
        {
            var status = await _connect.GetPinStatusAsync(deviceId, pin, cancellationToken).ConfigureAwait(false);
            if (status.IsExpired)
            {
                return Ok(new { confirmed = false, expired = true });
            }

            if (!status.IsConfirmed)
            {
                return Ok(new { confirmed = false, expired = false });
            }

            var auth = await _connect.AuthenticatePinAsync(deviceId, pin, cancellationToken).ConfigureAwait(false);
            var servers = await StoreConnectAndListServers(auth, cancellationToken).ConfigureAwait(false);
            return servers;
        }
        catch (ConnectClient.ConnectException ex)
        {
            _logger.LogWarning(ex, "PIN poll/exchange failed");
            return StatusCode(UpstreamFailed, new { error = $"PIN sign-in failed ({(int)ex.StatusCode})." });
        }
    }

    // ------------------------------------------------------- server selection

    /// <summary>Selects a target server and exchanges for a local session.</summary>
    /// <param name="request">The selection.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The link result.</returns>
    [HttpPost("SelectServer")]
    public async Task<ActionResult<object>> SelectServer(
        [FromBody] SelectServerRequest request, CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.SystemId))
        {
            return BadRequest(new { error = "systemId is required." });
        }

        var c = Config;
        if (string.IsNullOrEmpty(c.ConnectUserId) || string.IsNullOrEmpty(c.ConnectUserToken))
        {
            return BadRequest(new { error = "Not signed in to Emby Connect." });
        }

        var deviceId = EnsureDeviceId();
        try
        {
            var servers = await _connect.GetServersAsync(
                c.ConnectUserId, c.ConnectUserToken, deviceId, cancellationToken).ConfigureAwait(false);
            var server = servers.FirstOrDefault(s =>
                string.Equals(s.SystemId, request.SystemId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Id, request.SystemId, StringComparison.OrdinalIgnoreCase));
            if (server is null)
            {
                return NotFound(new { error = "That server is no longer linked to this Connect account." });
            }

            var url = server.ResolveUrl(request.PreferRemote);
            if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(server.AccessKey))
            {
                return StatusCode(UpstreamFailed, new { error = "The selected server has no usable URL or access key." });
            }

            var exchange = await _connect.ExchangeAsync(
                url, c.ConnectUserId, server.AccessKey, deviceId, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(exchange.AccessToken) || string.IsNullOrEmpty(exchange.LocalUserId))
            {
                return StatusCode(UpstreamFailed, new { error = "Exchange did not return a local session." });
            }

            c.ServerSystemId = server.SystemId ?? string.Empty;
            c.ServerName = server.Name ?? url;
            c.ServerUrl = url;
            c.AccessKey = server.AccessKey!;
            c.LocalUserId = exchange.LocalUserId!;
            c.AccessToken = exchange.AccessToken!;
            Save();

            _logger.LogInformation("Emby Bridge linked to server {Name} ({Url})", c.ServerName, c.ServerUrl);
            return Ok(new { serverLinked = true, serverName = c.ServerName, serverUrl = c.ServerUrl });
        }
        catch (ConnectClient.ConnectException ex)
        {
            _logger.LogWarning(ex, "Server selection/exchange failed");
            return StatusCode(UpstreamFailed, new { error = $"Could not link that server ({(int)ex.StatusCode})." });
        }
    }

    // --------------------------------------------------------------- libraries

    /// <summary>Lists the linked server's libraries (views).</summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The libraries.</returns>
    [HttpGet("Libraries")]
    public async Task<ActionResult<object>> GetLibraries(CancellationToken cancellationToken)
    {
        var c = Config;
        if (!c.IsServerLinked)
        {
            return BadRequest(new { error = "No server linked yet." });
        }

        try
        {
            var deviceId = EnsureDeviceId();
            var token = c.AccessToken;
            IReadOnlyList<ServerView> views;
            try
            {
                views = await _connect.GetViewsAsync(
                    c.ServerUrl, c.LocalUserId, token, deviceId, cancellationToken).ConfigureAwait(false);
            }
            catch (ConnectClient.ConnectException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                await _session.RenewAsync(token, cancellationToken).ConfigureAwait(false);
                views = await _connect.GetViewsAsync(
                    c.ServerUrl, c.LocalUserId, c.AccessToken, deviceId, cancellationToken).ConfigureAwait(false);
            }

            return Ok(new
            {
                libraries = views.Select(v => new { id = v.Id, name = v.Name, type = v.CollectionType }),
                selectedLibraryIds = c.SelectedLibraryIds
            });
        }
        catch (ConnectClient.ConnectException ex)
        {
            // Still 401 after a renewal: the access key itself is no longer accepted.
            _logger.LogWarning(ex, "Listing libraries failed");
            return StatusCode(UpstreamFailed, new { error = $"Could not list libraries ({(int)ex.StatusCode}).", needsReauth = (int)ex.StatusCode == 401 });
        }
    }

    /// <summary>Saves the selected libraries and sync directory.</summary>
    /// <param name="request">The settings.</param>
    /// <returns>Ok.</returns>
    [HttpPost("Libraries")]
    public ActionResult<object> SaveLibraries([FromBody] SaveLibrariesRequest request)
    {
        if (request is null)
        {
            return BadRequest(new { error = "Body required." });
        }

        var c = Config;
        c.SelectedLibraryIds = request.LibraryIds ?? Array.Empty<string>();
        c.SyncDirectory = request.SyncDirectory?.Trim() ?? string.Empty;
        c.StreamBaseUrl = request.StreamBaseUrl?.Trim().TrimEnd('/') ?? string.Empty;
        c.UseEmbyFileDetails = request.UseEmbyFileDetails ?? c.UseEmbyFileDetails;
        c.PreferCompatibleAudio = request.PreferCompatibleAudio ?? c.PreferCompatibleAudio;
        Save();
        return Ok(new { saved = true });
    }

    // ----------------------------------------------------------------- sign out

    /// <summary>Clears all stored Connect/server credentials and selections.</summary>
    /// <returns>Ok.</returns>
    [HttpPost("SignOut")]
    public ActionResult<object> ResetLink()
    {
        var c = Config;
        c.ConnectUserId = string.Empty;
        c.ConnectUserToken = string.Empty;
        c.ServerSystemId = string.Empty;
        c.ServerName = string.Empty;
        c.ServerUrl = string.Empty;
        c.AccessKey = string.Empty;
        c.LocalUserId = string.Empty;
        c.AccessToken = string.Empty;
        c.SelectedLibraryIds = Array.Empty<string>();
        c.StreamSecret = string.Empty;
        Save();
        return Ok(new { signedOut = true });
    }

    // ------------------------------------------------------------ stream relay

    /// <summary>
    /// Playback relay: proxies the remote Emby original stream on demand, forwarding
    /// Range so seeking works. Anonymous because Jellyfin's player/ffmpeg fetches the
    /// .strm URL directly; the link's signature is what grants access (see
    /// <see cref="StreamLink"/>). An expired Emby token is renewed and the request retried once.
    /// </summary>
    /// <param name="itemId">The remote Emby item id.</param>
    /// <param name="sig">The link's signature.</param>
    /// <param name="type">"audio" for an audiobook.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A task that completes when the response has been streamed.</returns>
    [AllowAnonymous]
    [HttpGet("Stream/{itemId}")]
    public async Task Stream(string itemId, [FromQuery] string? sig, [FromQuery] string? type, CancellationToken cancellationToken)
    {
        if (!StreamLink.IsValid(itemId, sig))
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var c = Config;
        if (!c.IsServerLinked)
        {
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        await _relay.RunAsync(itemId, type == "audio", HttpContext, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ shared

    private async Task<ActionResult<object>> StoreConnectAndListServers(
        ConnectAuthResult auth, CancellationToken cancellationToken)
    {
        var token = auth.ResolveToken();
        var userId = auth.ResolveUserId();
        if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(userId))
        {
            return StatusCode(UpstreamFailed, new { error = "Emby Connect did not return a usable token." });
        }

        var c = Config;
        c.ConnectUserId = userId;
        c.ConnectUserToken = token;
        Save();

        var servers = await _connect.GetServersAsync(userId, token, EnsureDeviceId(), cancellationToken).ConfigureAwait(false);
        return Ok(new
        {
            connectLinked = true,
            servers = servers.Select(s => new
            {
                systemId = string.IsNullOrEmpty(s.SystemId) ? s.Id : s.SystemId,
                name = s.Name,
                remoteUrl = s.RemoteAddress ?? s.Url,
                localUrl = s.LocalAddress
            })
        });
    }

    private string EnsureDeviceId()
    {
        var c = Config;
        if (string.IsNullOrEmpty(c.DeviceId))
        {
            c.DeviceId = Guid.NewGuid().ToString("N");
            Save();
        }

        return c.DeviceId;
    }

    /// <summary>Password sign-in request body.</summary>
    public class PasswordRequest
    {
        /// <summary>Gets or sets the Connect username or email.</summary>
        public string NameOrEmail { get; set; } = string.Empty;

        /// <summary>Gets or sets the password.</summary>
        public string Password { get; set; } = string.Empty;
    }

    /// <summary>Server selection request body.</summary>
    public class SelectServerRequest
    {
        /// <summary>Gets or sets the chosen server's system id.</summary>
        public string SystemId { get; set; } = string.Empty;

        /// <summary>Gets or sets a value indicating whether to prefer the remote (WAN) URL.</summary>
        public bool PreferRemote { get; set; } = true;
    }

    /// <summary>Request body for starting a sync.</summary>
    public class StartSyncRequest
    {
        /// <summary>Gets or sets a value indicating whether to compare everything.</summary>
        public bool Full { get; set; }

        /// <summary>Gets or sets a value indicating whether to remove vanished titles however many there are.</summary>
        public bool AllowRemovals { get; set; }
    }

    /// <summary>Request body for saving the library selection.</summary>
    public class SaveLibrariesRequest
    {
        /// <summary>Gets or sets the selected library ids.</summary>
        public string[]? LibraryIds { get; set; }

        /// <summary>Gets or sets the local sync directory.</summary>
        public string? SyncDirectory { get; set; }

        /// <summary>Gets or sets the base URL the .strm files point at.</summary>
        public string? StreamBaseUrl { get; set; }

        /// <summary>Gets or sets whether file details and subtitles come from Emby (null keeps the setting).</summary>
        public bool? UseEmbyFileDetails { get; set; }

        /// <summary>Gets or sets whether widely playable sound tracks are preferred (null keeps the setting).</summary>
        public bool? PreferCompatibleAudio { get; set; }
    }
}
