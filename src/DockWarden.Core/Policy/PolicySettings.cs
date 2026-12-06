using System.Globalization;
using DockWarden.Core.Cleanup;

namespace DockWarden.Core.Policy;

public enum PolicyMode { Daily, EveryHours }

/// <summary>Automatic cleanup. Off until the user turns it on. Volumes can't be part of it (no CleanupKind for them).</summary>
public sealed class PolicySettings : ScheduleSettings
{
    /// <summary>Conservative defaults for unattended runs.</summary>
    public CleanupOptions Rules { get; set; } = new()
    {
        RemoveStoppedContainers = true,
        StoppedContainerMinDays = 14,
        RemoveDanglingImages = true,
        RemoveOldUnusedImages = false,
        UnusedImageMinDays = 60,
        TrimBuildCache = true,
        BuildCacheCapGb = 20,
    };

    public IReadOnlyList<string> Validate()
    {
        var e = ValidateSchedule();
        if (Rules.StoppedContainerMinDays < 1) e.Add("Automatic runs need stopped containers to be at least 1 day old.");
        if (Rules.UnusedImageMinDays < 1) e.Add("Automatic runs need unused images to be at least 1 day old.");
        return e;
    }

    public string Describe() =>
        DescribeWhen() + ": " + Rules;
}

public sealed class NotificationSettings
{
    public bool Enabled { get; set; } = true;
    public bool PolicyResults { get; set; } = true;
    public bool DiskThresholds { get; set; } = true;
    public bool EngineProblems { get; set; } = true;
    public bool ShrinkSuggestion { get; set; } = true;
}
