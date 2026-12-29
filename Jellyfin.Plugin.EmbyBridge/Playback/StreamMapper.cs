using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.EmbyBridge.EmbyConnect.Models;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.EmbyBridge.Playback;

/// <summary>Turns Emby's description of a file into Jellyfin's.</summary>
public static class StreamMapper
{
    /// <summary>
    /// Maps the streams, or explains why Jellyfin should inspect the file itself. ffmpeg picks
    /// streams by position, so a list that might be out of step with the file is refused.
    /// </summary>
    /// <param name="item">The Emby item.</param>
    /// <param name="externalSubtitlePath">Gives the local path for a separate subtitle file, by Emby stream index and extension.</param>
    /// <param name="streams">The mapped streams.</param>
    /// <returns>Null when mapped, otherwise the reason to inspect the file.</returns>
    public static string? TryMap(
        PlayableItem item, Func<int, string, string> externalSubtitlePath, out List<MediaStream> streams)
    {
        streams = new List<MediaStream>();
        if (item.MediaSources.Count != 1)
        {
            // The relay plays Emby's default version, and the list does not say which that is.
            return $"{item.MediaSources.Count} versions";
        }

        var source = item.MediaSources[0];
        if (string.IsNullOrEmpty(source.Container) || string.IsNullOrEmpty(source.Id) || source.RunTimeTicks is null or <= 0)
        {
            return "incomplete file details";
        }

        if (!string.IsNullOrEmpty(source.VideoType) && !Is(source.VideoType, "VideoFile"))
        {
            return $"video type {source.VideoType}";
        }

        foreach (var s in source.MediaStreams.Where(s => !s.IsExternal).OrderBy(s => s.Index))
        {
            if (!Enum.TryParse<MediaStreamType>(s.Type, true, out var type) || type is MediaStreamType.Data or MediaStreamType.Lyric)
            {
                continue; // fonts and the like: harmless after the real streams, caught below when not
            }

            if (s.Index != streams.Count)
            {
                return "gaps in the stream list";
            }

            if (string.IsNullOrEmpty(s.Codec))
            {
                return $"stream {s.Index} has no codec";
            }

            streams.Add(Map(s, type));
        }

        var video = source.MediaStreams.FirstOrDefault(s => !s.IsExternal && Is(s.Type, "Video"));
        if (video is null || video.Width is null or <= 0 || video.Height is null or <= 0)
        {
            return "no usable video stream";
        }

        if (NeedsInspection(video))
        {
            return "video needs a closer look (Dolby Vision, incomplete HDR details or rotation)";
        }

        foreach (var s in source.MediaStreams.Where(s => s.IsExternal && Is(s.Type, "Subtitle")).OrderBy(s => s.Index))
        {
            var stream = Map(s, MediaStreamType.Subtitle);
            if (!stream.IsTextSubtitleStream)
            {
                continue;
            }

            stream.Index = streams.Count;
            stream.IsExternal = true;
            stream.Path = externalSubtitlePath(s.Index, SubtitleExtension(stream.Codec));
            streams.Add(stream);
        }

        return null;
    }

    /// <summary>Gets the format to ask Emby for: styled subtitles stay styled, the rest become srt.</summary>
    /// <param name="codec">The subtitle codec.</param>
    /// <returns>"ass" or "srt".</returns>
    public static string SubtitleExtension(string? codec) => Is(codec, "ass") || Is(codec, "ssa") ? "ass" : "srt";

    /// <summary>Maps the sound of an audiobook. A cover or a chapter track in the file is left out.</summary>
    /// <param name="item">The Emby item.</param>
    /// <param name="streams">The mapped streams.</param>
    /// <returns>Null when mapped, otherwise the reason to inspect the file.</returns>
    public static string? TryMapAudio(PlayableItem item, out List<MediaStream> streams)
    {
        streams = new List<MediaStream>();
        if (item.MediaSources.Count != 1)
        {
            return $"{item.MediaSources.Count} versions";
        }

        var source = item.MediaSources[0];
        if (string.IsNullOrEmpty(source.Container) || string.IsNullOrEmpty(source.Id) || source.RunTimeTicks is null or <= 0)
        {
            return "incomplete file details";
        }

        streams.AddRange(source.MediaStreams
            .Where(s => !s.IsExternal && Is(s.Type, "Audio") && !string.IsNullOrEmpty(s.Codec))
            .OrderBy(s => s.Index)
            .Select(s => Map(s, MediaStreamType.Audio)));
        return streams.Count == 0 ? "no usable sound" : null;
    }

    private static bool NeedsInspection(EmbyMediaStream video)
    {
        var hdr = $"{video.VideoRange} {video.ExtendedVideoType} {video.CodecTag} {video.Profile}";
        if (hdr.Contains("dolby", StringComparison.OrdinalIgnoreCase)
            || hdr.Contains("dovi", StringComparison.OrdinalIgnoreCase)
            || hdr.Contains("dvh", StringComparison.OrdinalIgnoreCase)
            || hdr.Contains("dav1", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return video.Rotation is not (null or 0)
            || (!string.IsNullOrEmpty(video.VideoRange) && !Is(video.VideoRange, "SDR") && string.IsNullOrEmpty(video.ColorTransfer));
    }

    private static MediaStream Map(EmbyMediaStream s, MediaStreamType type)
    {
        var codec = s.Codec?.ToLowerInvariant();
        var stream = new MediaStream
        {
            Type = type,
            Index = s.Index,
            Codec = type == MediaStreamType.Subtitle ? SubtitleCodec(codec) : codec,
            CodecTag = s.CodecTag,
            Language = s.Language,
            Title = s.Title,
            Profile = s.Profile,
            Level = s.Level,
            BitRate = s.BitRate is > 0 and <= int.MaxValue ? (int)s.BitRate : null,
            TimeBase = s.TimeBase,
            IsDefault = s.IsDefault,
            IsForced = s.IsForced,
            IsHearingImpaired = s.IsHearingImpaired
        };

        switch (type)
        {
            case MediaStreamType.Video:
            case MediaStreamType.EmbeddedImage:
                stream.Width = s.Width;
                stream.Height = s.Height;
                stream.BitDepth = s.BitDepth;
                stream.RefFrames = s.RefFrames;
                stream.AverageFrameRate = s.AverageFrameRate;
                stream.RealFrameRate = s.RealFrameRate;
                stream.AspectRatio = s.AspectRatio;
                stream.PixelFormat = s.PixelFormat;
                stream.ColorSpace = s.ColorSpace;
                stream.ColorTransfer = s.ColorTransfer;
                stream.ColorPrimaries = s.ColorPrimaries;
                stream.IsAnamorphic = s.IsAnamorphic;
                stream.IsInterlaced = s.IsInterlaced;
                stream.NalLengthSize = s.NalLengthSize;
                if (codec == "h264" && !string.IsNullOrEmpty(s.NalLengthSize))
                {
                    stream.IsAVC = s.NalLengthSize != "0";
                }

                break;
            case MediaStreamType.Audio:
                stream.Channels = s.Channels;
                stream.ChannelLayout = s.ChannelLayout;
                stream.SampleRate = s.SampleRate;
                stream.BitDepth = s.BitDepth;
                break;
        }

        return stream;
    }

    private static string? SubtitleCodec(string? codec) => codec switch
    {
        "srt" => "subrip",
        "vtt" => "webvtt",
        "pgs" or "pgssub" or "hdmv_pgs_subtitle" => "PGSSUB",
        "dvdsub" or "dvd_subtitle" or "vobsub" => "DVDSUB",
        "dvbsub" or "dvb_subtitle" => "DVBSUB",
        "dvb_teletext" => "DVBTXT",
        _ => codec
    };

    private static bool Is(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
