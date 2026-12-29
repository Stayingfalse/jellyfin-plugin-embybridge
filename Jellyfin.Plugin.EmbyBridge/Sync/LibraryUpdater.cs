using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.EmbyBridge.Books;
using Jellyfin.Plugin.EmbyBridge.ScheduledTasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EmbyBridge.Sync;

/// <summary>
/// Brings single titles up to date in Jellyfin, so a sync that added a few does not need a
/// library scan. Jellyfin's own file monitor is no use here: it merges changes to
/// neighbouring folders into a refresh of the folder above, which is the whole library.
/// </summary>
public class LibraryUpdater
{
    // Beyond this many titles one library scan is quicker, and tidies up at the end.
    private const int TitleLimit = 1000;

    private static readonly TimeSpan ScanWait = TimeSpan.FromMinutes(30);

    private readonly ILibraryManager _library;
    private readonly IProviderManager _providers;
    private readonly ILibraryMonitor _monitor;
    private readonly IFileSystem _files;
    private readonly ILogger<LibraryUpdater> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryUpdater"/> class.
    /// </summary>
    /// <param name="library">Jellyfin's library.</param>
    /// <param name="providers">Refreshes items.</param>
    /// <param name="monitor">Jellyfin's file monitor.</param>
    /// <param name="files">Jellyfin's file access.</param>
    /// <param name="logger">The logger.</param>
    public LibraryUpdater(
        ILibraryManager library,
        IProviderManager providers,
        ILibraryMonitor monitor,
        IFileSystem files,
        ILogger<LibraryUpdater> logger)
    {
        _library = library;
        _providers = providers;
        _monitor = monitor;
        _files = files;
        _logger = logger;
    }

    /// <summary>Keeps Jellyfin's file monitor from reacting to the files a sync writes.</summary>
    /// <param name="syncDirectory">The sync directory.</param>
    /// <returns>Dispose it when the sync is over.</returns>
    public IDisposable HoldMonitor(string syncDirectory) => new MonitorHold(_monitor, syncDirectory);

    /// <summary>Adds, refreshes or removes titles in Jellyfin to match the files.</summary>
    /// <param name="syncDirectory">The sync directory.</param>
    /// <param name="titles">Title folders, relative to the sync directory. Finished ones are taken off the list.</param>
    /// <param name="everything">Whether the list is incomplete, so that only a library scan will do.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>Whether Jellyfin is up to date, or a scan that will see to it is queued.</returns>
    public async Task<bool> ApplyAsync(
        string syncDirectory, List<string> titles, bool everything, CancellationToken cancellationToken)
    {
        if (everything || titles.Count > TitleLimit)
        {
            _logger.LogInformation("Emby Bridge: asking Jellyfin for a library scan ({Count} titles changed).", titles.Count);
            _library.QueueLibraryScan();
            titles.Clear();
            return true;
        }

        if (titles.Count == 0)
        {
            return true;
        }

        // Two writers for the same titles would get in each other's way.
        var deadline = DateTime.UtcNow + ScanWait;
        while (_library.IsScanRunning)
        {
            if (DateTime.UtcNow > deadline)
            {
                _logger.LogInformation(
                    "Emby Bridge: a library scan is still running; {Count} titles are left for the next sync.", titles.Count);
                return false;
            }

            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }

        var options = new MetadataRefreshOptions(new DirectoryService(_files));
        _library.ClearIgnoreRuleCache();
        int added = 0, refreshed = 0, removed = 0;

        // Removals first: a renamed title hands its watched status on to the new one.
        foreach (var title in titles.OrderBy(x => Directory.Exists(Path.Combine(syncDirectory, x))).ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                switch (await ApplyAsync(Path.Combine(syncDirectory, title), options, cancellationToken).ConfigureAwait(false))
                {
                    case Outcome.Added: added++; break;
                    case Outcome.Refreshed: refreshed++; break;
                    case Outcome.Removed: removed++; break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Emby Bridge: could not update {Title} in Jellyfin; the next library scan will.", title);
            }

            titles.Remove(title);
        }

        _library.ClearIgnoreRuleCache();
        _logger.LogInformation(
            "Emby Bridge: titles in Jellyfin: {Added} added, {Refreshed} refreshed, {Removed} removed.", added, refreshed, removed);
        return true;
    }

    private async Task<Outcome> ApplyAsync(string path, MetadataRefreshOptions options, CancellationToken ct)
    {
        // A film is known by its file, a series by its folder. An audiobook can be either.
        var kind = Path.GetFileName(Path.GetDirectoryName(path));
        var movieFile = Path.Combine(path, Path.GetFileName(path) + ".strm");
        var isMovie = string.Equals(kind, LibrarySyncTask.MoviesFolder, StringComparison.Ordinal);
        if (string.Equals(kind, LibrarySyncTask.BooksFolder, StringComparison.Ordinal))
        {
            var single = _library.FindByPath(movieFile, false);
            isMovie = Directory.Exists(path) ? BookFolder.SingleLink(Directory.EnumerateFiles(path)) is not null : single is not null;
            if ((isMovie ? _library.FindByPath(path, true) : single) is { } former)
            {
                // It has become a book in parts, or the other way round.
                _library.DeleteItem(former, new DeleteOptions { DeleteFileLocation = false }, true);
            }
        }

        var item = isMovie ? _library.FindByPath(movieFile, false) : _library.FindByPath(path, true);

        if (isMovie ? !File.Exists(movieFile) : !Directory.Exists(path))
        {
            if (item is null)
            {
                return Outcome.None;
            }

            _library.DeleteItem(item, new DeleteOptions { DeleteFileLocation = false }, true);
            return Outcome.Removed;
        }

        if (item is not null)
        {
            await RefreshAsync(item, options, ct).ConfigureAwait(false);
            return Outcome.Refreshed;
        }

        if (_library.FindByPath(Path.GetDirectoryName(path)!, true) is not Folder root)
        {
            return Outcome.None; // no Jellyfin library on this folder yet; adding one scans it
        }

        // What Folder does for each of its new children during a scan.
        var found = _library.ResolvePaths(
            [_files.GetDirectoryInfo(path)],
            options.DirectoryService,
            root,
            _library.GetLibraryOptions(root),
            _library.GetContentType(root)).ToList();
        foreach (var child in found)
        {
            child.SetParent(root);
        }

        _library.CreateItems(found, root, ct);
        root.Children = null; // drop the cached list
        foreach (var child in found)
        {
            await RefreshAsync(child, options, ct).ConfigureAwait(false);
        }

        return found.Count > 0 ? Outcome.Added : Outcome.None;
    }

    /// <summary>Refreshes a title, then gives it the watched status a removed one with the same ids left behind.</summary>
    private async Task RefreshAsync(BaseItem item, MetadataRefreshOptions options, CancellationToken ct)
    {
        await _providers.RefreshFullItem(item, options, ct).ConfigureAwait(false);
        await item.ReattachUserDataAsync(ct).ConfigureAwait(false);
        if (item is Folder folder)
        {
            foreach (var child in folder.GetRecursiveChildren(x => !x.IsFolder))
            {
                await child.ReattachUserDataAsync(ct).ConfigureAwait(false);
            }
        }
    }

    private enum Outcome
    {
        None,
        Added,
        Refreshed,
        Removed
    }

    private sealed class MonitorHold : IDisposable
    {
        private readonly ILibraryMonitor _monitor;
        private readonly string[] _paths;

        public MonitorHold(ILibraryMonitor monitor, string syncDirectory)
        {
            _monitor = monitor;
            _paths = [Path.Combine(syncDirectory, LibrarySyncTask.MoviesFolder), Path.Combine(syncDirectory, LibrarySyncTask.ShowsFolder), Path.Combine(syncDirectory, LibrarySyncTask.BooksFolder)];
            foreach (var path in _paths)
            {
                monitor.ReportFileSystemChangeBeginning(path);
            }
        }

        public void Dispose()
        {
            foreach (var path in _paths)
            {
                _monitor.ReportFileSystemChangeComplete(path, false);
            }
        }
    }
}
