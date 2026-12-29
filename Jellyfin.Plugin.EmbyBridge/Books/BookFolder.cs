using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Jellyfin.Plugin.EmbyBridge.ScheduledTasks;

namespace Jellyfin.Plugin.EmbyBridge.Books;

/// <summary>
/// The folder the sync writes audiobooks to, one subfolder per book. A book in one file has one link
/// there; a book in parts has one for each, and a file about the book as a whole.
/// </summary>
public static class BookFolder
{
    /// <summary>The file that describes a book in parts.</summary>
    public const string BookFile = "book.nfo";

    /// <summary>Gets whether a path is the subfolder of one of the plugin's audiobooks.</summary>
    /// <param name="path">A folder.</param>
    /// <returns>True when it is.</returns>
    public static bool IsBook(string? path)
    {
        var sync = Plugin.Instance?.Configuration.SyncDirectory;
        return !string.IsNullOrWhiteSpace(sync)
            && !string.IsNullOrEmpty(path)
            && string.Equals(
                Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)),
                Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(sync)), LibrarySyncTask.BooksFolder),
                StringComparison.Ordinal);
    }

    /// <summary>Gets whether a path is one of the plugin's audiobook links.</summary>
    /// <param name="path">A file.</param>
    /// <returns>True when it is.</returns>
    public static bool IsLink(string? path)
        => string.Equals(Path.GetExtension(path), ".strm", StringComparison.Ordinal) && IsBook(Path.GetDirectoryName(path));

    /// <summary>
    /// Reads the link of an audiobook. Jellyfin forgets it, and that there is one, whenever it saves an
    /// audiobook: it keeps those for videos only.
    /// </summary>
    /// <param name="path">The audiobook's file.</param>
    /// <returns>The link, or null when the plugin did not write the file.</returns>
    public static string? ReadLink(string? path)
    {
        if (!IsLink(path))
        {
            return null;
        }

        try
        {
            return File.ReadAllText(path!).Trim();
        }
        catch (IOException)
        {
            return null; // removed since
        }
    }

    /// <summary>Gets the one link of a book in one file.</summary>
    /// <param name="files">The files in the book's folder.</param>
    /// <returns>The link, or null for a book in parts.</returns>
    public static string? SingleLink(IEnumerable<string> files)
    {
        var links = files.Where(x => string.Equals(Path.GetExtension(x), ".strm", StringComparison.Ordinal)).Take(2).ToList();
        return links.Count == 1 ? links[0] : null;
    }
}

/// <summary>What the sync knows about a book, or about one of its parts. Kept next to the links.</summary>
public sealed record BookDetails
{
    /// <summary>Gets the title of the book or part.</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>Gets the title of the book.</summary>
    public string Book { get; init; } = string.Empty;

    /// <summary>Gets the authors.</summary>
    public IReadOnlyList<string> Authors { get; init; } = [];

    /// <summary>Gets the narrators.</summary>
    public IReadOnlyList<string> Narrators { get; init; } = [];

    /// <summary>Gets the genres.</summary>
    public IReadOnlyList<string> Genres { get; init; } = [];

    /// <summary>Gets the year.</summary>
    public int? Year { get; init; }

    /// <summary>Gets the description.</summary>
    public string? Overview { get; init; }

    /// <summary>Gets the position of a part within its book.</summary>
    public int? Part { get; init; }

    /// <summary>Gets the length in ticks.</summary>
    public long? Ticks { get; init; }

    /// <summary>Gets the chapters within the file.</summary>
    public IReadOnlyList<(long Start, string Name)> Chapters { get; init; } = [];

    /// <summary>Reads a file written from <see cref="ToXml"/>.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The details, or null when there is no such file.</returns>
    public static BookDetails? Read(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var root = XDocument.Load(path).Root!;
        return new BookDetails
        {
            Title = (string?)root.Element("title") ?? string.Empty,
            Book = (string?)root.Element("book") ?? string.Empty,
            Authors = root.Elements("author").Select(x => x.Value).ToList(),
            Narrators = root.Elements("narrator").Select(x => x.Value).ToList(),
            Genres = root.Elements("genre").Select(x => x.Value).ToList(),
            Year = (int?)root.Element("year"),
            Overview = (string?)root.Element("plot"),
            Part = (int?)root.Element("part"),
            Ticks = (long?)root.Element("ticks"),
            Chapters = root.Elements("chapter").Select(x => ((long)x.Attribute("start")!, x.Value)).ToList()
        };
    }

    /// <summary>Describes the book as XML.</summary>
    /// <param name="clean">Drops characters XML cannot hold.</param>
    /// <returns>The root element.</returns>
    public XElement ToXml(Func<string, string> clean)
    {
        var root = new XElement("audiobook", new XElement("title", clean(Title)), new XElement("book", clean(Book)));
        root.Add(Authors.Select(x => new XElement("author", clean(x))));
        root.Add(Narrators.Select(x => new XElement("narrator", clean(x))));
        root.Add(Genres.Select(x => new XElement("genre", clean(x))));
        if (Year is > 0)
        {
            root.Add(new XElement("year", Year));
        }

        if (!string.IsNullOrEmpty(Overview))
        {
            root.Add(new XElement("plot", clean(Overview)));
        }

        if (Part is not null)
        {
            root.Add(new XElement("part", Part));
        }

        if (Ticks is > 0)
        {
            root.Add(new XElement("ticks", Ticks));
        }

        root.Add(Chapters.Select(x => new XElement(
            "chapter", new XAttribute("start", x.Start.ToString(CultureInfo.InvariantCulture)), clean(x.Name))));
        return root;
    }
}
