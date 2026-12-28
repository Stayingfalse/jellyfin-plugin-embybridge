using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.EmbyBridge.Playback;

/// <summary>Why a bridged title cannot play. Each has its own video.</summary>
public enum PlaybackFault
{
    /// <summary>The Emby server does not answer.</summary>
    Down,

    /// <summary>The Emby server does not accept the plugin's sign-in.</summary>
    Login,

    /// <summary>The Emby server no longer has the title.</summary>
    Gone
}

/// <summary>
/// The videos shown in place of a title that cannot play, and who is being shown one. They are
/// four hours long, so that resuming partway works and nothing moves on to the next episode.
/// </summary>
public sealed class PlaybackNotices : IDisposable
{
    private const string Version = "1";
    private const long RunTimeTicks = 4 * TimeSpan.TicksPerHour;
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(6);

    private readonly IHttpContextAccessor _http;
    private readonly string _directory;
    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private readonly Dictionary<Guid, List<Viewer>> _viewers = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackNotices"/> class.
    /// </summary>
    /// <param name="paths">The server's folders.</param>
    /// <param name="http">The current request, which tells devices apart.</param>
    public PlaybackNotices(IApplicationPaths paths, IHttpContextAccessor http)
    {
        _http = http;
        _directory = Path.Combine(paths.CachePath, "embybridge", "notices");
    }

    /// <summary>Notes that the current device gets a notice instead of the title.</summary>
    /// <param name="itemId">The Jellyfin item.</param>
    /// <param name="userId">The user.</param>
    /// <param name="fault">The fault.</param>
    public void Show(Guid itemId, Guid userId, PlaybackFault fault)
    {
        var device = CurrentDevice();
        lock (_viewers)
        {
            Remove(itemId, userId, device);
            foreach (var old in _viewers.Where(v => v.Value.All(e => e.Expires < DateTime.UtcNow)).Select(v => v.Key).ToList())
            {
                _viewers.Remove(old);
            }

            if (!_viewers.TryGetValue(itemId, out var viewers))
            {
                _viewers[itemId] = viewers = new List<Viewer>();
            }

            viewers.Add(new Viewer(userId, device, fault, DateTime.UtcNow + Lifetime));
        }
    }

    /// <summary>Notes that the title itself plays (again) for this user or device.</summary>
    /// <param name="itemId">The Jellyfin item.</param>
    /// <param name="userId">The user.</param>
    public void Clear(Guid itemId, Guid userId)
    {
        var device = CurrentDevice();
        lock (_viewers)
        {
            Remove(itemId, userId, device);
        }
    }

    /// <summary>Gets the notice the current request's device is being shown, if any.</summary>
    /// <param name="itemId">The Jellyfin item.</param>
    /// <returns>The fault, or null to play the title.</returns>
    public PlaybackFault? ForCurrentDevice(Guid itemId)
    {
        lock (_viewers)
        {
            if (!_viewers.TryGetValue(itemId, out var viewers))
            {
                return null;
            }

            // Someone else may be watching the real thing. Only a request that does not say
            // which device it is for is matched on the title alone.
            var device = CurrentDevice();
            return viewers.LastOrDefault(v => v.Expires > DateTime.UtcNow
                && (device is null || v.Device is null || string.Equals(v.Device, device, StringComparison.Ordinal)))?.Fault;
        }
    }

    /// <summary>Gets whether a user is being shown a notice for a title.</summary>
    /// <param name="itemId">The Jellyfin item.</param>
    /// <param name="userId">The user.</param>
    /// <returns>True when progress reports are about the notice, not the title.</returns>
    public bool IsShowing(Guid itemId, Guid userId)
    {
        lock (_viewers)
        {
            return _viewers.TryGetValue(itemId, out var viewers)
                && viewers.Any(v => v.UserId.Equals(userId) && v.Expires > DateTime.UtcNow);
        }
    }

    /// <summary>Describes a notice the way Jellyfin describes a title's file.</summary>
    /// <param name="sourceId">The id of the title's own source, which is what players ask for.</param>
    /// <param name="fault">The fault.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The media source.</returns>
    public async Task<MediaSourceInfo> GetSourceAsync(string sourceId, PlaybackFault fault, CancellationToken cancellationToken)
    {
        var path = await GetFileAsync(fault, cancellationToken).ConfigureAwait(false);
        var size = new FileInfo(path).Length;
        return new MediaSourceInfo
        {
            Id = sourceId,
            Name = "Emby Bridge",
            ETag = "embybridge-" + fault + Version,
            Path = path,
            Protocol = MediaProtocol.File,
            Container = "mp4",
            VideoType = VideoType.VideoFile,
            Size = size,
            Bitrate = 72_000,
            RunTimeTicks = RunTimeTicks,
            DefaultAudioStreamIndex = 1,
            DefaultAudioIndexSource = AudioIndexSource.User,
            MediaAttachments = Array.Empty<MediaAttachment>(),
            MediaStreams =
            [
                new MediaStream
                {
                    Type = MediaStreamType.Video, Index = 0, Codec = "h264", CodecTag = "avc1", Profile = "Main", Level = 31,
                    Width = 1280, Height = 720, AspectRatio = "16:9", PixelFormat = "yuv420p", BitDepth = 8, RefFrames = 1,
                    AverageFrameRate = 5, RealFrameRate = 5, BitRate = 8_000, IsAVC = true, NalLengthSize = "4", IsDefault = true
                },
                new MediaStream
                {
                    Type = MediaStreamType.Audio, Index = 1, Codec = "aac", CodecTag = "mp4a", Profile = "LC",
                    Channels = 2, ChannelLayout = "stereo", SampleRate = 48_000, BitRate = 64_000, IsDefault = true
                }
            ]
        };
    }

    private async Task<string> GetFileAsync(PlaybackFault fault, CancellationToken cancellationToken)
    {
        var name = fault.ToString().ToLowerInvariant();
        var path = Path.Combine(_directory, $"{name}-{Version}.mp4");
        if (File.Exists(path))
        {
            return path;
        }

        await _fileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(_directory);
                var partial = path + ".part";
                await using (var packed = typeof(PlaybackNotices).Assembly
                    .GetManifestResourceStream($"Jellyfin.Plugin.EmbyBridge.Playback.Notices.{name}.mp4.br")!)
                await using (var unpacked = new BrotliStream(packed, CompressionMode.Decompress))
                await using (var file = File.Create(partial))
                {
                    await unpacked.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
                }

                File.Move(partial, path, overwrite: true);
            }

            return path;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    private void Remove(Guid itemId, Guid userId, string? device)
    {
        if (_viewers.TryGetValue(itemId, out var viewers))
        {
            viewers.RemoveAll(v => v.UserId.Equals(userId) || (device is not null && v.Device == device));
            if (viewers.Count == 0)
            {
                _viewers.Remove(itemId);
            }
        }
    }

    private string? CurrentDevice()
    {
        var context = _http.HttpContext;
        if (context is null)
        {
            return null;
        }

        var device = context.User.FindFirst("Jellyfin-DeviceId")?.Value;
        if (string.IsNullOrEmpty(device))
        {
            device = context.Request.Query["deviceId"].ToString();
        }

        return string.IsNullOrEmpty(device) ? null : device;
    }

    /// <inheritdoc />
    public void Dispose() => _fileLock.Dispose();

    private sealed record Viewer(Guid UserId, string? Device, PlaybackFault Fault, DateTime Expires);
}
