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
    /// <summary>The path all links share.</summary>
    public const string RoutePrefix = "/EmbyBridge/Stream/";

    // Emby serves sound from another address than video, so the link has to say which it is.
    private const string AudioMark = "&type=audio";

    private static readonly object SecretLock = new();

    /// <summary>Builds the signed link for an item.</summary>
    /// <param name="baseUrl">This Jellyfin server's base URL, without a trailing slash.</param>
    /// <param name="itemId">The remote Emby item id.</param>
    /// <param name="audio">Whether the item is sound only.</param>
    /// <returns>The link.</returns>
    public static string Build(string baseUrl, string itemId, bool audio = false)
        => $"{baseUrl}{RoutePrefix}{Uri.EscapeDataString(itemId)}?sig={Sign(EnsureSecret(), itemId)}{(audio ? AudioMark : string.Empty)}";

    /// <summary>Reads the item id from one of this plugin's links.</summary>
    /// <param name="link">A link, such as the content of a .strm file.</param>
    /// <returns>The Emby item id, or null when the link is not a validly signed one.</returns>
    public static string? TryGetItemId(string? link)
    {
        var start = link?.IndexOf(RoutePrefix, StringComparison.Ordinal) ?? -1;
        if (start < 0)
        {
            return null;
        }

        var rest = link![(start + RoutePrefix.Length)..].Trim();
        var query = rest.IndexOf("?sig=", StringComparison.Ordinal);
        if (query <= 0)
        {
            return null;
        }

        var itemId = Uri.UnescapeDataString(rest[..query]);
        return IsValid(itemId, rest[(query + 5)..].Split('&')[0]) ? itemId : null;
    }

    /// <summary>Gets the item id from a link whatever its signature. Never use it to grant access.</summary>
    /// <param name="link">The content of a .strm file.</param>
    /// <returns>The item id, or null when it is not a relay link.</returns>
    public static string? PeekItemId(string? link)
    {
        var start = link?.IndexOf(RoutePrefix, StringComparison.Ordinal) ?? -1;
        var id = start < 0 ? string.Empty : link![(start + RoutePrefix.Length)..].Split('?')[0].Trim();
        return id.Length == 0 ? null : Uri.UnescapeDataString(id);
    }

    /// <summary>Gets whether a link was written by this plugin, even if it no longer works.</summary>
    /// <param name="link">A link, such as the content of a .strm file.</param>
    /// <returns>True for a current or outdated link.</returns>
    public static bool IsBridgeLink(string? link)
        => link?.Contains(RoutePrefix, StringComparison.Ordinal) == true;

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
