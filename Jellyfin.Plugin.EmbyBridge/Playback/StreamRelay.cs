using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.EmbyBridge.EmbyConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EmbyBridge.Playback;

/// <summary>
/// Passes a video from Emby to a player. When the connection to Emby drops partway, it is
/// reopened at the same byte; the player only notices if that outlasts its buffer.
/// </summary>
public sealed class StreamRelay
{
    private const int BufferSize = 128 * 1024;
    private static readonly TimeSpan OpenWindow = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ReopenWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(20);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly EmbySession _session;
    private readonly ILogger<StreamRelay> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamRelay"/> class.
    /// </summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="session">Renews the Emby session when its token is rejected.</param>
    /// <param name="logger">The logger.</param>
    public StreamRelay(IHttpClientFactory httpClientFactory, EmbySession session, ILogger<StreamRelay> logger)
    {
        _httpClientFactory = httpClientFactory;
        _session = session;
        _logger = logger;
    }

    /// <summary>Answers a player's request for an item's video or sound.</summary>
    /// <param name="itemId">The Emby item id.</param>
    /// <param name="audio">Whether the item is sound only.</param>
    /// <param name="context">The player's request.</param>
    /// <param name="cancellationToken">Cancelled when the player goes away.</param>
    /// <returns>A task that completes when the video, or the requested part, has been sent.</returns>
    public async Task RunAsync(string itemId, bool audio, HttpContext context, CancellationToken cancellationToken)
    {
        var range = context.Request.Headers.Range.ToString();
        var upstream = await OpenAsync(itemId, audio, string.IsNullOrEmpty(range) ? null : range, OpenWindow, cancellationToken)
            .ConfigureAwait(false);
        if (upstream is null)
        {
            _logger.LogWarning("Emby Bridge: could not open the stream for item {ItemId}", itemId);
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            return;
        }

        try
        {
            WriteHeaders(upstream, context.Response);
            var length = upstream.Content.Headers.ContentLength;
            var start = upstream.Content.Headers.ContentRange?.From ?? 0;
            var total = upstream.Content.Headers.ContentRange?.Length ?? length;
            long sent = 0;

            while (true)
            {
                sent += await CopyAsync(upstream, context.Response.Body, cancellationToken).ConfigureAwait(false);
                if (sent >= (length ?? 0))
                {
                    return; // all sent, or a length Emby never stated, which cannot be checked or resumed
                }

                upstream.Dispose();
                var watch = Stopwatch.StartNew();
                var next = await OpenAsync(itemId, audio, $"bytes={start + sent}-{start + length - 1}", ReopenWindow, cancellationToken)
                    .ConfigureAwait(false);
                if (next is null || !Continues(next, start + sent, total))
                {
                    next?.Dispose();
                    _logger.LogWarning("Emby Bridge: the stream for item {ItemId} was cut off and could not be resumed", itemId);
                    context.Abort(); // a clean end would look like the end of the video
                    return;
                }

                _logger.LogInformation(
                    "Emby Bridge: resumed the stream for item {ItemId} after {Seconds:0.0} s", itemId, watch.Elapsed.TotalSeconds);
                upstream = next;
            }
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is OperationCanceledException or IOException)
        {
            // The player seeked or stopped: normal, nothing to do.
        }
        finally
        {
            upstream.Dispose();
        }
    }

    // Returns the bytes passed on before the end of the response, a dropped connection or a stall.
    private static async Task<long> CopyAsync(HttpResponseMessage upstream, Stream target, CancellationToken cancellationToken)
    {
        long copied = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            stall.CancelAfter(StallTimeout);
            await using var source = await upstream.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            while (true)
            {
                int read;
                try
                {
                    stall.CancelAfter(StallTimeout);
                    read = await source.ReadAsync(buffer.AsMemory(0, BufferSize), stall.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                    && ex is IOException or HttpRequestException or OperationCanceledException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return copied;
                }

                if (read == 0)
                {
                    return copied;
                }

                // A paused player can hold up a write for as long as it likes.
                stall.CancelAfter(Timeout.InfiniteTimeSpan);
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                copied += read;
            }
        }
        finally
        {
            stall.Dispose();
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // Keeps trying for the given time. Null when Emby did not answer properly by then.
    private async Task<HttpResponseMessage?> OpenAsync(
        string itemId, bool audio, string? range, TimeSpan window, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var pause = TimeSpan.FromMilliseconds(500);
        while (true)
        {
            try
            {
                var response = await SendAsync(itemId, audio, range, cancellationToken).ConfigureAwait(false);
                if ((int)response.StatusCode < 500)
                {
                    return response;
                }

                response.Dispose();
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                && ex is ConnectClient.ConnectException or HttpRequestException or OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _logger.LogDebug(ex, "Emby Bridge: opening item {ItemId} failed", itemId);
            }

            if (watch.Elapsed + pause > window)
            {
                return null;
            }

            await Task.Delay(pause, cancellationToken).ConfigureAwait(false);
            pause = TimeSpan.FromSeconds(Math.Min(pause.TotalSeconds * 2, 8));
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string itemId, bool audio, string? range, CancellationToken cancellationToken)
    {
        var c = Plugin.Instance!.Configuration;
        var token = c.AccessToken;
        var response = await SendOnceAsync(token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            await _session.RenewAsync(token, cancellationToken).ConfigureAwait(false);
            response = await SendOnceAsync(c.AccessToken).ConfigureAwait(false);
        }

        return response;

        async Task<HttpResponseMessage> SendOnceAsync(string accessToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(HeaderTimeout);
            using var request = new HttpRequestMessage(
                HttpMethod.Get, $"{c.ServerUrl}/emby/{(audio ? "Audio" : "Videos")}/{Uri.EscapeDataString(itemId)}/stream?Static=true");
            request.Headers.TryAddWithoutValidation("X-Emby-Token", accessToken);
            if (range is not null)
            {
                request.Headers.TryAddWithoutValidation("Range", range);
            }

            return await _httpClientFactory.CreateClient()
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
    }

    private static bool Continues(HttpResponseMessage response, long from, long? total)
    {
        var range = response.Content.Headers.ContentRange;
        return response.StatusCode == HttpStatusCode.PartialContent
            && range?.From == from
            && range.Length == total; // another length means the file was replaced in the meantime
    }

    private static void WriteHeaders(HttpResponseMessage upstream, HttpResponse response)
    {
        response.StatusCode = (int)upstream.StatusCode;
        HttpContentHeaders headers = upstream.Content.Headers;
        if (headers.ContentType is not null)
        {
            response.ContentType = headers.ContentType.ToString();
        }

        response.ContentLength = headers.ContentLength;
        if (headers.ContentRange is not null)
        {
            response.Headers.ContentRange = headers.ContentRange.ToString();
        }

        response.Headers.AcceptRanges = upstream.Headers.AcceptRanges.Count > 0
            ? string.Join(", ", upstream.Headers.AcceptRanges)
            : "bytes";
    }
}
