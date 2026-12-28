using System;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.EmbyBridge.Configuration;

namespace Jellyfin.Plugin.EmbyBridge;

/// <summary>
/// Builds and checks the signed relay links written to .strm files. The relay cannot ask
/// for a Jellyfin login (ffmpeg and players fetch the link directly), so the signature is
/// what stops anyone from streaming an item by guessing its id.
/// </summary>
public static class StreamLink
{
    private static readonly object SecretLock = new();

    /// <summary>Builds the signed link for an item.</summary>
    /// <param name="baseUrl">This Jellyfin server's base URL, without a trailing slash.</param>
    /// <param name="itemId">The remote Emby item id.</param>
    /// <returns>The link.</returns>
    public static string Build(string baseUrl, string itemId)
        => $"{baseUrl}/EmbyBridge/Stream/{Uri.EscapeDataString(itemId)}?sig={Sign(EnsureSecret(), itemId)}";

    /// <summary>Checks a link's signature.</summary>
    /// <param name="itemId">The requested item id.</param>
    /// <param name="signature">The signature from the link.</param>
    /// <returns>True when the signature belongs to the item.</returns>
    public static bool IsValid(string itemId, string? signature)
    {
        var secret = Plugin.Instance!.Configuration.StreamSecret;
        if (string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(signature))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(Sign(secret, itemId)),
            Encoding.UTF8.GetBytes(signature));
    }

    private static string Sign(string secret, string itemId)
        => Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(itemId)));

    private static string EnsureSecret()
    {
        lock (SecretLock)
        {
            PluginConfiguration c = Plugin.Instance!.Configuration;
            if (string.IsNullOrEmpty(c.StreamSecret))
            {
                c.StreamSecret = RandomNumberGenerator.GetHexString(64, lowercase: true);
                Plugin.Instance.SaveConfiguration();
            }

            return c.StreamSecret;
        }
    }
}
