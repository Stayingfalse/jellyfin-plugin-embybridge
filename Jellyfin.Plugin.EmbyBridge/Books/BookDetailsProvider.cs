using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Chapters;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.EmbyBridge.Books;

/// <summary>
/// Gives the plugin's audiobooks their details in Jellyfin, which has no metadata files of its own for
/// them. Runs last, because inspecting a file would put the title from its tags in place.
/// </summary>
public class BookDetailsProvider :
    ICustomMetadataProvider<AudioBook>, ICustomMetadataProvider<Folder>, IHasItemChangeMonitor, IHasOrder
{
    private readonly ILibraryManager _library;
    private readonly IChapterManager _chapters;

    /// <summary>
    /// Initializes a new instance of the <see cref="BookDetailsProvider"/> class.
    /// </summary>
    /// <param name="library">Jellyfin's library.</param>
    /// <param name="chapters">Jellyfin's store of chapters.</param>
    public BookDetailsProvider(ILibraryManager library, IChapterManager chapters)
    {
        _library = library;
        _chapters = chapters;
    }

    /// <inheritdoc />
    public string Name => "Emby Bridge";

    /// <inheritdoc />
    public int Order => int.MaxValue;

    /// <inheritdoc />
    public bool HasChanged(BaseItem item, IDirectoryService directoryService)
        => DetailsFile(item) is { } file && File.Exists(file) && File.GetLastWriteTimeUtc(file) > item.DateLastSaved;

    /// <inheritdoc />
    public Task<ItemUpdateType> FetchAsync(AudioBook item, MetadataRefreshOptions options, CancellationToken cancellationToken)
    {
        if (DetailsFile(item) is not { } file || BookDetails.Read(file) is not { } book)
        {
            return Task.FromResult(ItemUpdateType.None);
        }

        Apply(item, book);
        item.Album = book.Book;
        item.AlbumArtists = book.Authors;
        item.Artists = book.Authors;
        item.IndexNumber = book.Part;
        item.ParentIndexNumber = null;
        item.RunTimeTicks = book.Ticks ?? item.RunTimeTicks;
        if (!item.LockedFields.Contains(MetadataField.Cast))
        {
            _library.UpdatePeople(item, People(book));
        }

        if (book.Chapters.Count > 0)
        {
            _chapters.SaveChapters(item, book.Chapters
                .Select(x => new ChapterInfo { StartPositionTicks = x.Start, Name = x.Name }).ToList());
        }

        return Task.FromResult(ItemUpdateType.MetadataImport);
    }

    /// <inheritdoc />
    public Task<ItemUpdateType> FetchAsync(Folder item, MetadataRefreshOptions options, CancellationToken cancellationToken)
    {
        if (DetailsFile(item) is not { } file || BookDetails.Read(file) is not { } book)
        {
            return Task.FromResult(ItemUpdateType.None);
        }

        // Folders have no authors in Jellyfin.
        var by = string.Join(". ", new[] { Credit("By", book.Authors), Credit("Read by", book.Narrators) }.OfType<string>());
        Apply(item, book with { Overview = string.Join("\n\n", new[] { by.Length > 0 ? by + "." : null, book.Overview }.Where(x => !string.IsNullOrEmpty(x))) });
        return Task.FromResult(ItemUpdateType.MetadataImport);
    }

    private static string? Credit(string word, IReadOnlyList<string> names) => names.Count == 0 ? null : $"{word} {string.Join(", ", names)}";

    private static string? DetailsFile(BaseItem item) => item switch
    {
        AudioBook when BookFolder.IsLink(item.Path) => Path.ChangeExtension(item.Path, ".nfo"),
        Folder when item.GetType() == typeof(Folder) && BookFolder.IsBook(item.Path) => Path.Combine(item.Path, BookFolder.BookFile),
        _ => null
    };

    private static void Apply(BaseItem item, BookDetails book)
    {
        if (!item.LockedFields.Contains(MetadataField.Name))
        {
            item.Name = book.Title;
        }

        if (!item.LockedFields.Contains(MetadataField.Overview))
        {
            item.Overview = book.Overview;
        }

        if (!item.LockedFields.Contains(MetadataField.Genres))
        {
            item.Genres = book.Genres.ToArray();
        }

        item.ProductionYear = book.Year;
        item.PremiereDate = book.Year is >= 1 and <= 9999 ? new DateTime(book.Year.Value, 1, 1, 0, 0, 0, DateTimeKind.Utc) : null;
    }

    private static List<PersonInfo> People(BookDetails book)
        => book.Authors.Select(x => new PersonInfo { Name = x, Type = PersonKind.Author })
            .Concat(book.Narrators.Select(x => new PersonInfo { Name = x, Type = PersonKind.Narrator })).ToList();
}
