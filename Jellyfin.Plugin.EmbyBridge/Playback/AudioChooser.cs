using System;
using System.Linq;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.EmbyBridge.Playback;

/// <summary>Picks a sound track that most devices play without converting.</summary>
public static class AudioChooser
{
    private static readonly string[] Easy = ["aac", "ac3", "eac3", "mp3"];
    private static readonly string[] SideTracks = ["comment", "descri", "narrat", "isolated"];

    /// <summary>
    /// Moves the default from a DTS, TrueHD or similar track to an AAC or Dolby Digital one in the
    /// same language, if there is one. A track the user chose earlier is left alone.
    /// </summary>
    /// <param name="source">The media source about to be offered to a player.</param>
    public static void PreferCompatible(MediaSourceInfo source)
    {
        if (source.DefaultAudioIndexSource.HasFlag(AudioIndexSource.User))
        {
            return;
        }

        var current = source.GetDefaultAudioStream(source.DefaultAudioStreamIndex);
        if (current is null || IsEasy(current))
        {
            return;
        }

        var better = source.MediaStreams
            .Where(s => s.Type == MediaStreamType.Audio
                && IsEasy(s)
                && !IsSideTrack(s)
                && string.Equals(s.Language ?? string.Empty, current.Language ?? string.Empty, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.Channels ?? 0)
            .ThenBy(s => s.Index)
            .FirstOrDefault();
        if (better is not null)
        {
            source.DefaultAudioStreamIndex = better.Index;

            // Otherwise Jellyfin only considers tracks the file itself marks as default.
            source.DefaultAudioIndexSource = AudioIndexSource.User;
        }
    }

    private static bool IsEasy(MediaStream s) => Easy.Contains(s.Codec, StringComparer.OrdinalIgnoreCase);

    private static bool IsSideTrack(MediaStream s)
        => s.IsHearingImpaired
            || (s.Title is not null && SideTracks.Any(w => s.Title.Contains(w, StringComparison.OrdinalIgnoreCase)));
}
