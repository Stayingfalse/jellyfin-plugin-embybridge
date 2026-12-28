using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Threading;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EmbyBridge.Sync;

/// <summary>Keeps the <see cref="SyncState"/> on disk and passes requests from the plugin page to the task.</summary>
public class SyncStore
{
    private readonly string _path;
    private readonly ILogger<SyncStore> _logger;
    private readonly Lock _lock = new();
    private SyncRequest _request = new(false, false);

    /// <summary>
    /// Initializes a new instance of the <see cref="SyncStore"/> class.
    /// </summary>
    /// <param name="paths">Jellyfin's folders.</param>
    /// <param name="logger">The logger.</param>
    public SyncStore(IApplicationPaths paths, ILogger<SyncStore> logger)
    {
        _path = Path.Combine(paths.DataPath, "embybridge", "sync.json");
        _logger = logger;
    }

    private string FilesPath => Path.Combine(Path.GetDirectoryName(_path)!, "files.json.gz");

    /// <summary>Reads the state. A missing or unreadable file gives an empty one, which leads to a full check.</summary>
    /// <returns>The state.</returns>
    public SyncState Load()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_path))
                {
                    return JsonSerializer.Deserialize<SyncState>(File.ReadAllText(_path)) ?? new SyncState();
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Emby Bridge: could not read {Path}; the next sync checks everything.", _path);
            }

            return new SyncState();
        }
    }

    /// <summary>Writes the state.</summary>
    /// <param name="state">The state.</param>
    public void Save(SyncState state)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path + ".new", JsonSerializer.Serialize(state));
            File.Move(_path + ".new", _path, overwrite: true);
        }
    }

    /// <summary>Reads which file each Emby item has. Empty when unknown, which leads to a full check.</summary>
    /// <returns>Paths relative to the sync directory, by Emby id.</returns>
    public Dictionary<string, string> LoadFiles()
    {
        try
        {
            if (File.Exists(FilesPath))
            {
                using var file = new GZipStream(File.OpenRead(FilesPath), CompressionMode.Decompress);
                if (JsonSerializer.Deserialize<Dictionary<string, string>>(file) is { } files)
                {
                    return files;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Emby Bridge: could not read {Path}; the next sync checks everything.", FilesPath);
        }

        return new Dictionary<string, string>(StringComparer.Ordinal);
    }

    /// <summary>Writes which file each Emby item has.</summary>
    /// <param name="files">Paths relative to the sync directory, by Emby id.</param>
    public void SaveFiles(Dictionary<string, string> files)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilesPath)!);
        using (var file = new GZipStream(File.Create(FilesPath + ".new"), CompressionLevel.Fastest))
        {
            JsonSerializer.Serialize(file, files);
        }

        File.Move(FilesPath + ".new", FilesPath, overwrite: true);
    }

    /// <summary>Sets what the next run should do beyond the usual.</summary>
    /// <param name="request">The request.</param>
    public void Ask(SyncRequest request)
    {
        lock (_lock)
        {
            _request = request;
        }
    }

    /// <summary>Takes the request for this run.</summary>
    /// <returns>The request.</returns>
    public SyncRequest TakeRequest()
    {
        lock (_lock)
        {
            var request = _request;
            _request = new SyncRequest(false, false);
            return request;
        }
    }
}

/// <summary>What someone asked for on the plugin page.</summary>
/// <param name="Full">Compare everything.</param>
/// <param name="AllowRemovals">Remove vanished titles however many there are.</param>
public record SyncRequest(bool Full, bool AllowRemovals);
