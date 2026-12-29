using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;

namespace Jellyfin.Plugin.EmbyBridge.Books;

/// <summary>
/// Reminds Jellyfin that an audiobook is a link, before it inspects the file. Otherwise it would take
/// the small file with the link for the sound itself.
/// </summary>
public class BookLinkProvider : ICustomMetadataProvider<AudioBook>, IPreRefreshProvider, IHasItemChangeMonitor, IHasOrder
{
    /// <inheritdoc />
    public string Name => "Emby Bridge links";

    /// <inheritdoc />
    public int Order => -1;

    /// <summary>Jellyfin asks this before deciding whether the file needs inspecting.</summary>
    /// <inheritdoc />
    public bool HasChanged(BaseItem item, IDirectoryService directoryService)
    {
        Remind(item);
        return false;
    }

    /// <inheritdoc />
    public Task<ItemUpdateType> FetchAsync(AudioBook item, MetadataRefreshOptions options, CancellationToken cancellationToken)
    {
        Remind(item);
        return Task.FromResult(ItemUpdateType.None);
    }

    private static void Remind(BaseItem item)
    {
        if (item is AudioBook && BookFolder.ReadLink(item.Path) is { } link)
        {
            item.IsShortcut = true;
            item.ShortcutPath = link;
        }
    }
}
