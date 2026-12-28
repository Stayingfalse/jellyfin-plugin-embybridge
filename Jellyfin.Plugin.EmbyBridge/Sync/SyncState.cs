using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.EmbyBridge.Sync;

/// <summary>What the sync remembers between runs.</summary>
public class SyncState
{
    /// <summary>Gets or sets when the last completed run started. Changes on Emby since then are still to be fetched.</summary>
    public DateTime? SyncedUpTo { get; set; }

    /// <summary>Gets or sets when everything was last compared.</summary>
    public DateTime? LastFullCheck { get; set; }

    /// <summary>Gets or sets a hash of the settings the files on disk were written with.</summary>
    public string Fingerprint { get; set; } = string.Empty;

    /// <summary>Gets or sets how many items Emby had, by library and type.</summary>
    public Dictionary<string, int> Counts { get; set; } = new();

    /// <summary>Gets or sets the title folders Jellyfin has not been told about yet.</summary>
    public List<string> PendingTitles { get; set; } = new();

    /// <summary>
    /// Gets or sets a value indicating whether a run is under way. Still set at the next start
    /// when Jellyfin was stopped in the middle, so <see cref="PendingTitles"/> is incomplete.
    /// </summary>
    public bool InProgress { get; set; }

    /// <summary>Gets or sets the result of the last run.</summary>
    public SyncReport? LastRun { get; set; }
}

/// <summary>The outcome of one sync, for the plugin page.</summary>
public class SyncReport
{
    /// <summary>Gets or sets the start time.</summary>
    public DateTime Started { get; set; }

    /// <summary>Gets or sets the end time.</summary>
    public DateTime Finished { get; set; }

    /// <summary>Gets or sets a value indicating whether everything was compared.</summary>
    public bool Full { get; set; }

    /// <summary>Gets or sets a value indicating whether the run got to the end.</summary>
    public bool Succeeded { get; set; }

    /// <summary>Gets or sets what went wrong, or what needs attention.</summary>
    public string? Message { get; set; }

    /// <summary>Gets or sets the number of films and episodes added.</summary>
    public int Added { get; set; }

    /// <summary>Gets or sets the number of films, series and episodes changed.</summary>
    public int Updated { get; set; }

    /// <summary>Gets or sets the number of films and episodes removed.</summary>
    public int Removed { get; set; }

    /// <summary>Gets or sets the number of removals that were held back because there were so many.</summary>
    public int HeldBack { get; set; }

    /// <summary>Gets or sets the number of items that could not be written.</summary>
    public int Failed { get; set; }

    /// <summary>Gets or sets the number of images fetched.</summary>
    public int Images { get; set; }

    /// <summary>Gets or sets the number of images that could not be fetched.</summary>
    public int ImagesFailed { get; set; }

    /// <summary>Gets or sets the first few additions.</summary>
    public List<string> AddedNames { get; set; } = new();
}
