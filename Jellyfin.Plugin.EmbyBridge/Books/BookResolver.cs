using System.IO;
using System.Linq;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Resolvers;

namespace Jellyfin.Plugin.EmbyBridge.Books;

/// <summary>
/// Recognises the plugin's audiobooks in a Books library. Jellyfin itself does not follow the link of
/// a book in one file, and guesses parts from file names, which hides some books.
/// </summary>
public class BookResolver : IItemResolver
{
    /// <inheritdoc />
    public ResolverPriority Priority => ResolverPriority.Plugin;

    /// <inheritdoc />
    public BaseItem? ResolvePath(ItemResolveArgs args)
    {
        if (args.GetCollectionType() != CollectionType.books)
        {
            return null;
        }

        if (!args.IsDirectory)
        {
            return BookFolder.IsLink(args.Path) ? new AudioBook { IsShortcut = true, IsInMixedFolder = true } : null;
        }

        if (!BookFolder.IsBook(args.Path))
        {
            return null;
        }

        return BookFolder.SingleLink(args.FileSystemChildren.Where(x => !x.IsDirectory).Select(x => x.FullName)) is { } link
            ? new AudioBook { Path = link, Name = Path.GetFileName(args.Path), IsShortcut = true, IsInMixedFolder = false }
            : new Folder();
    }
}
