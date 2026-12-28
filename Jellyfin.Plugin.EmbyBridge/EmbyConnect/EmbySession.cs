using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EmbyBridge.EmbyConnect;

/// <summary>
/// Renews the exchanged Emby session. Shared by the sync task, the config page and the
/// stream relay, so that simultaneous rejections lead to one exchange, not several.
/// </summary>
public sealed class EmbySession : IDisposable
{
    private readonly ConnectClient _connect;
    private readonly ILogger<EmbySession> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="EmbySession"/> class.
    /// </summary>
    /// <param name="connect">The Emby Connect client.</param>
    /// <param name="logger">The logger.</param>
    public EmbySession(ConnectClient connect, ILogger<EmbySession> logger)
    {
        _connect = connect;
        _logger = logger;
    }

    /// <summary>
    /// Exchanges the stored access key for a new session, unless another caller has
    /// already replaced the rejected token.
    /// </summary>
    /// <param name="rejectedToken">The token the server answered 401 to.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>True when the configuration now holds a different token.</returns>
    public async Task<bool> RenewAsync(string rejectedToken, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var c = Plugin.Instance!.Configuration;
            if (!c.IsServerLinked)
            {
                return false; // signed out in the meantime
            }

            if (!string.Equals(c.AccessToken, rejectedToken, StringComparison.Ordinal))
            {
                return true;
            }

            _logger.LogInformation("Emby Bridge: local token rejected (401); re-exchanging access key.");
            var result = await _connect.ExchangeAsync(
                c.ServerUrl, c.ConnectUserId, c.AccessKey, c.DeviceId, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(result.AccessToken) || string.IsNullOrEmpty(result.LocalUserId))
            {
                return false;
            }

            c.AccessToken = result.AccessToken;
            c.LocalUserId = result.LocalUserId;
            Plugin.Instance.SaveConfiguration();
            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => _lock.Dispose();
}
