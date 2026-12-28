using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.EmbyBridge.EmbyConnect.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EmbyBridge.EmbyConnect;

/// <summary>
/// Talks to Emby Connect (sign-in, server listing) and to a target Emby server
/// (token exchange, views). All calls run server-side, out of the browser.
/// </summary>
public class ConnectClient
{
    /// <summary>The app name reported to Emby Connect (X-Application / Client).</summary>
    public const string AppName = "JellyfinBridge";

    /// <summary>The app version reported to Emby Connect.</summary>
    public const string AppVersion = "1.0.0";

    private const string ConnectBase = "https://connect.emby.media/service";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ConnectClient> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ConnectClient"/> class.
    /// </summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="logger">The logger.</param>
    public ConnectClient(IHttpClientFactory httpClientFactory, ILogger<ConnectClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>Thrown when a Connect/server call returns a non-success status.</summary>
    public sealed class ConnectException : Exception
    {
        /// <summary>Initializes a new instance of the <see cref="ConnectException"/> class.</summary>
        /// <param name="statusCode">The HTTP status code.</param>
        /// <param name="message">The message.</param>
        public ConnectException(HttpStatusCode statusCode, string message)
            : base(message) => StatusCode = statusCode;

        /// <summary>Gets the HTTP status code.</summary>
        public HttpStatusCode StatusCode { get; }
    }

    // ---------------------------------------------------------------- password

    /// <summary>Authenticates against Emby Connect with username/email + password.</summary>
    /// <param name="nameOrEmail">The Connect username or email.</param>
    /// <param name="rawpw">The raw password.</param>
    /// <param name="deviceId">The stable device id.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The authentication result.</returns>
    public async Task<ConnectAuthResult> AuthenticatePasswordAsync(
        string nameOrEmail, string rawpw, string deviceId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ConnectBase}/user/authenticate");
        ApplyConnectHeaders(request, deviceId);
        var payload = JsonSerializer.Serialize(new { nameOrEmail, rawpw });
        request.Content = JsonBody(payload);

        var body = await SendAsync(request, "authenticate", cancellationToken).ConfigureAwait(false);
        return Deserialize<ConnectAuthResult>(body, "authenticate");
    }

    // --------------------------------------------------------------------- pin

    /// <summary>Creates a new Connect PIN for the TV-style sign-in flow.</summary>
    /// <param name="deviceId">The stable device id.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The created PIN.</returns>
    public async Task<PinResult> CreatePinAsync(string deviceId, CancellationToken cancellationToken)
    {
        // NOTE: PIN endpoint shapes are lightly documented. Payload uses deviceId + appName;
        // raw responses are logged (debug) so the exact shape can be confirmed/adjusted.
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ConnectBase}/pin");
        ApplyConnectHeaders(request, deviceId);
        var payload = JsonSerializer.Serialize(new { deviceId, appName = AppName });
        request.Content = JsonBody(payload);

        var body = await SendAsync(request, "pin/create", cancellationToken).ConfigureAwait(false);
        return Deserialize<PinResult>(body, "pin/create");
    }

    /// <summary>Polls the status of a Connect PIN.</summary>
    /// <param name="deviceId">The device id bound to the PIN.</param>
    /// <param name="pin">The PIN code.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The PIN status.</returns>
    public async Task<PinResult> GetPinStatusAsync(string deviceId, string pin, CancellationToken cancellationToken)
    {
        var url = $"{ConnectBase}/pin?deviceId={Uri.EscapeDataString(deviceId)}&pin={Uri.EscapeDataString(pin)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyConnectHeaders(request, deviceId);

        var body = await SendAsync(request, "pin/poll", cancellationToken).ConfigureAwait(false);
        return Deserialize<PinResult>(body, "pin/poll");
    }

    /// <summary>
    /// Authenticates a confirmed PIN, returning a Connect user token + id.
    /// </summary>
    /// <remarks>
    /// Confirmed against the live API: <c>/service/pin/exchange</c> does not exist (404),
    /// whereas <c>POST /service/pin/authenticate</c> does. Poll until the PIN reports
    /// <see cref="PinResult.IsConfirmed"/>, then call this.
    /// </remarks>
    /// <param name="deviceId">The device id bound to the PIN.</param>
    /// <param name="pin">The confirmed PIN code.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The authentication result.</returns>
    public async Task<ConnectAuthResult> AuthenticatePinAsync(string deviceId, string pin, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ConnectBase}/pin/authenticate");
        ApplyConnectHeaders(request, deviceId);
        var payload = JsonSerializer.Serialize(new { deviceId, pin });
        request.Content = JsonBody(payload);

        var body = await SendAsync(request, "pin/authenticate", cancellationToken).ConfigureAwait(false);
        return Deserialize<ConnectAuthResult>(body, "pin/authenticate");
    }

    // ----------------------------------------------------------------- servers

    /// <summary>Lists the servers linked to the Connect account.</summary>
    /// <param name="connectUserId">The Connect user id.</param>
    /// <param name="connectUserToken">The Connect user token.</param>
    /// <param name="deviceId">The stable device id.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The linked servers.</returns>
    public async Task<IReadOnlyList<ConnectServer>> GetServersAsync(
        string connectUserId, string connectUserToken, string deviceId, CancellationToken cancellationToken)
    {
        var url = $"{ConnectBase}/servers?userId={Uri.EscapeDataString(connectUserId)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyConnectHeaders(request, deviceId);
        request.Headers.TryAddWithoutValidation("X-Connect-UserToken", connectUserToken);

        var body = await SendAsync(request, "servers", cancellationToken).ConfigureAwait(false);
        return Deserialize<List<ConnectServer>>(body, "servers");
    }

    // ---------------------------------------------------------------- exchange

    /// <summary>Exchanges a per-server Connect access key for a local server session.</summary>
    /// <param name="serverUrl">The target server base URL (no trailing slash).</param>
    /// <param name="connectUserId">The Connect user id.</param>
    /// <param name="accessKey">The per-server Connect access key.</param>
    /// <param name="deviceId">The stable device id.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The exchange result (local user id + access token).</returns>
    public async Task<ExchangeResult> ExchangeAsync(
        string serverUrl, string connectUserId, string accessKey, string deviceId, CancellationToken cancellationToken)
    {
        var url = $"{serverUrl}/Connect/Exchange?format=json&ConnectUserId={Uri.EscapeDataString(connectUserId)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("X-Emby-Token", accessKey);
        request.Headers.TryAddWithoutValidation("X-Emby-Authorization", BuildAuthorization(deviceId, null));

        var body = await SendAsync(request, "exchange", cancellationToken).ConfigureAwait(false);
        return Deserialize<ExchangeResult>(body, "exchange");
    }

    // ------------------------------------------------------------------- views

    /// <summary>Lists the target server's libraries (views) for the local user.</summary>
    /// <param name="serverUrl">The target server base URL.</param>
    /// <param name="localUserId">The local user id.</param>
    /// <param name="accessToken">The local access token.</param>
    /// <param name="deviceId">The stable device id.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The server's views.</returns>
    public async Task<IReadOnlyList<ServerView>> GetViewsAsync(
        string serverUrl, string localUserId, string accessToken, string deviceId, CancellationToken cancellationToken)
    {
        var url = $"{serverUrl}/emby/Users/{Uri.EscapeDataString(localUserId)}/Views";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("X-Emby-Token", accessToken);
        request.Headers.TryAddWithoutValidation("X-Emby-Authorization", BuildAuthorization(deviceId, accessToken));

        var body = await SendAsync(request, "views", cancellationToken).ConfigureAwait(false);
        return Deserialize<ItemsResult<ServerView>>(body, "views").Items;
    }

    // ------------------------------------------------------------------- items

    /// <summary>Fetches one page of items of a given type from a library (ParentId).</summary>
    /// <typeparam name="T">The item model to deserialize.</typeparam>
    /// <param name="serverUrl">The target server base URL.</param>
    /// <param name="localUserId">The local user id.</param>
    /// <param name="accessToken">The local access token.</param>
    /// <param name="parentId">The library (view) id.</param>
    /// <param name="includeItemTypes">Comma-separated item types, e.g. "Movie", "Series", "Episode".</param>
    /// <param name="fields">Comma-separated extra Fields to request (may be empty).</param>
    /// <param name="filter">Further query parameters (may be empty).</param>
    /// <param name="startIndex">The page offset.</param>
    /// <param name="limit">The page size (0 counts only).</param>
    /// <param name="deviceId">The stable device id.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A page of items plus the total record count.</returns>
    public async Task<ItemsResult<T>> GetItemsPageAsync<T>(
        string serverUrl, string localUserId, string accessToken, string parentId,
        string includeItemTypes, string fields, string filter, int startIndex, int limit, string deviceId,
        CancellationToken cancellationToken)
    {
        var query =
            $"Recursive=true&IncludeItemTypes={includeItemTypes}"
            + $"&StartIndex={startIndex}&Limit={limit}&SortBy=SortName&EnableTotalRecordCount=true";
        if (!string.IsNullOrEmpty(parentId))
        {
            query += $"&ParentId={Uri.EscapeDataString(parentId)}";
        }

        if (!string.IsNullOrEmpty(fields))
        {
            query += $"&Fields={fields}";
        }

        if (!string.IsNullOrEmpty(filter))
        {
            query += $"&{filter}";
        }

        var url = $"{serverUrl}/emby/Users/{Uri.EscapeDataString(localUserId)}/Items?{query}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("X-Emby-Token", accessToken);
        request.Headers.TryAddWithoutValidation("X-Emby-Authorization", BuildAuthorization(deviceId, accessToken));

        var body = await SendAsync(request, $"items/{includeItemTypes}", cancellationToken).ConfigureAwait(false);
        return Deserialize<ItemsResult<T>>(body, "items");
    }

    /// <summary>Fetches one item with the details of its file(s).</summary>
    /// <param name="serverUrl">The target server base URL.</param>
    /// <param name="localUserId">The local user id.</param>
    /// <param name="accessToken">The local access token.</param>
    /// <param name="itemId">The item id.</param>
    /// <param name="deviceId">The stable device id.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The item.</returns>
    public async Task<PlayableItem> GetPlayableItemAsync(
        string serverUrl, string localUserId, string accessToken, string itemId, string deviceId, CancellationToken cancellationToken)
    {
        var url = $"{serverUrl}/emby/Users/{Uri.EscapeDataString(localUserId)}/Items/{Uri.EscapeDataString(itemId)}?Fields=MediaSources,Chapters";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("X-Emby-Token", accessToken);
        request.Headers.TryAddWithoutValidation("X-Emby-Authorization", BuildAuthorization(deviceId, accessToken));

        var body = await SendAsync(request, "item", cancellationToken).ConfigureAwait(false);
        return Deserialize<PlayableItem>(body, "item");
    }

    /// <summary>Checks that an Emby server, and not just something in front of it, answers.</summary>
    /// <param name="serverUrl">The server base URL.</param>
    /// <param name="timeout">How long to wait.</param>
    /// <returns>True when Emby itself answered.</returns>
    public async Task<bool> IsEmbyAsync(string serverUrl, TimeSpan timeout)
    {
        using var cancel = new CancellationTokenSource(timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{serverUrl}/emby/System/Info/Public");
            var body = await SendAsync(request, "ping", cancel.Token).ConfigureAwait(false);
            return !string.IsNullOrEmpty(Deserialize<ServerView>(body, "ping").Id);
        }
        catch (Exception ex) when (ex is ConnectException or HttpRequestException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Downloads an image or subtitle to a file. Returns false (no throw) when there is none.</summary>
    /// <param name="absoluteUrl">The full image URL on the target server.</param>
    /// <param name="accessToken">The local access token.</param>
    /// <param name="deviceId">The stable device id.</param>
    /// <param name="destFile">The destination file path.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>True when a file was written.</returns>
    public async Task<bool> TryDownloadAsync(
        string absoluteUrl, string accessToken, string deviceId, string destFile, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, absoluteUrl);
        request.Headers.TryAddWithoutValidation("X-Emby-Token", accessToken);
        request.Headers.TryAddWithoutValidation("X-Emby-Authorization", BuildAuthorization(deviceId, accessToken));

        var client = _httpClientFactory.CreateClient();
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new ConnectException(response.StatusCode, $"download returned {(int)response.StatusCode}");
        }

        // Written under another name first, so a cut-off download is not taken for the image.
        var partial = destFile + ".part";
        try
        {
            await using (var fs = File.Create(partial))
            {
                await response.Content.CopyToAsync(fs, cancellationToken).ConfigureAwait(false);
            }

            File.Move(partial, destFile, overwrite: true);
        }
        catch
        {
            File.Delete(partial);
            throw;
        }

        return true;
    }

    // ----------------------------------------------------------------- helpers

    private void ApplyConnectHeaders(HttpRequestMessage request, string deviceId)
    {
        request.Headers.TryAddWithoutValidation("X-Application", $"{AppName}/{AppVersion}");
        request.Headers.TryAddWithoutValidation("X-Emby-Authorization", BuildAuthorization(deviceId, null));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    /// <summary>
    /// Emby Connect answers 400 to "application/json; charset=utf-8", which is what
    /// StringContent sends when it is given an encoding.
    /// </summary>
    private static StringContent JsonBody(string payload)
        => new(payload, new MediaTypeHeaderValue("application/json"));

    private static string BuildAuthorization(string deviceId, string? token)
    {
        var value = string.Format(
            CultureInfo.InvariantCulture,
            "MediaBrowser Client=\"{0}\", Device=\"Jellyfin\", DeviceId=\"{1}\", Version=\"{2}\"",
            AppName,
            deviceId,
            AppVersion);
        if (!string.IsNullOrEmpty(token))
        {
            value += $", Token=\"{token}\"";
        }

        return value;
    }

    private async Task<string> SendAsync(HttpRequestMessage request, string label, CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient();
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        // Raw bodies help confirm the under-documented PIN shapes. Debug level only.
        _logger.LogDebug("EmbyConnect {Label} -> {Status}: {Body}", label, (int)response.StatusCode, body);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("EmbyConnect {Label} failed: {Status}", label, (int)response.StatusCode);
            throw new ConnectException(response.StatusCode, $"{label} returned {(int)response.StatusCode}");
        }

        return body;
    }

    private T Deserialize<T>(string body, string label)
    {
        try
        {
            var value = JsonSerializer.Deserialize<T>(body, JsonOptions);
            if (value is null)
            {
                throw new ConnectException(HttpStatusCode.OK, $"{label} returned an empty body");
            }

            return value;
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "EmbyConnect {Label} returned unparseable JSON", label);
            throw new ConnectException(HttpStatusCode.OK, $"{label} returned unparseable JSON");
        }
    }
}
