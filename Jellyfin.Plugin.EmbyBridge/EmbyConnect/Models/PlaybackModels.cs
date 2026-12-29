using System.Collections.Generic;

namespace Jellyfin.Plugin.EmbyBridge.EmbyConnect.Models;

/// <summary>An Emby item with the details of its file(s), from Users/{id}/Items/{itemId}.</summary>
public class PlayableItem
{
    /// <summary>Gets or sets the kind of item: Movie, Episode or Audio.</summary>
    public string? Type { get; set; }

    /// <summary>Gets or sets the item's files. More than one when the title has several versions.</summary>
    public List<EmbyMediaSource> MediaSources { get; set; } = new();

    /// <summary>Gets or sets the chapters, among them the marks for intros and credits.</summary>
    public List<EmbyChapter>? Chapters { get; set; }
}

/// <summary>A chapter, or a mark Emby made for its skip buttons.</summary>
public class EmbyChapter
{
    /// <summary>Gets or sets where it starts.</summary>
    public long StartPositionTicks { get; set; }

    /// <summary>Gets or sets the title.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the kind: Chapter, IntroStart, IntroEnd or CreditsStart.</summary>
    public string? MarkerType { get; set; }
}

/// <summary>One file of an Emby item.</summary>
public class EmbyMediaSource
{
    /// <summary>Gets or sets the media source id.</summary>
    public string? Id { get; set; }

    /// <summary>Gets or sets the container, e.g. "mkv".</summary>
    public string? Container { get; set; }

    /// <summary>Gets or sets the file size in bytes.</summary>
    public long? Size { get; set; }

    /// <summary>Gets or sets the overall bitrate.</summary>
    public long? Bitrate { get; set; }

    /// <summary>Gets or sets the runtime in ticks.</summary>
    public long? RunTimeTicks { get; set; }

    /// <summary>Gets or sets the video type: "VideoFile", or a disc image or folder.</summary>
    public string? VideoType { get; set; }

    /// <summary>Gets or sets the streams.</summary>
    public List<EmbyMediaStream> MediaStreams { get; set; } = new();
}

/// <summary>One stream of an Emby file. Property names match Emby's JSON.</summary>
public class EmbyMediaStream
{
#pragma warning disable CS1591 // Names are self-explanatory and mirror Emby's.
    public string? Type { get; set; }

    public int Index { get; set; }

    public string? Codec { get; set; }

    public string? CodecTag { get; set; }

    public string? Language { get; set; }

    public string? Title { get; set; }

    public string? Profile { get; set; }

    public double? Level { get; set; }

    public long? BitRate { get; set; }

    public int? BitDepth { get; set; }

    public int? RefFrames { get; set; }

    public int? Width { get; set; }

    public int? Height { get; set; }

    public float? AverageFrameRate { get; set; }

    public float? RealFrameRate { get; set; }

    public string? AspectRatio { get; set; }

    public string? PixelFormat { get; set; }

    public string? ColorSpace { get; set; }

    public string? ColorTransfer { get; set; }

    public string? ColorPrimaries { get; set; }

    public string? VideoRange { get; set; }

    public string? ExtendedVideoType { get; set; }

    public int? Rotation { get; set; }

    public string? NalLengthSize { get; set; }

    public string? TimeBase { get; set; }

    public string? ChannelLayout { get; set; }

    public int? Channels { get; set; }

    public int? SampleRate { get; set; }

    public bool? IsAnamorphic { get; set; }

    public bool IsInterlaced { get; set; }

    public bool IsDefault { get; set; }

    public bool IsForced { get; set; }

    public bool IsHearingImpaired { get; set; }

    public bool IsExternal { get; set; }
#pragma warning restore CS1591
}
