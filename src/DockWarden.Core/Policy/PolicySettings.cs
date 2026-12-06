using System.Globalization;
using DockWarden.Core.Cleanup;

namespace DockWarden.Core.Policy;

public enum PolicyMode { Daily, EveryHours }

/// <summary>Automatic cleanup. Off until the user turns it on. Volumes can't be part of it (no CleanupKind for them).</summary>
public sealed class PolicySettings
{
    public bool Enabled { get; set; } = false;
    public PolicyMode Mode { get; set; } = PolicyMode.Daily;
    /// <summary>Local time of day for <see cref="PolicyMode.Daily"/>, "HH:mm".</summary>
    public string DailyTime { get; set; } = "03:00";
    public int IntervalHours { get; set; } = 24;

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

    public DateTimeOffset? EnabledAt { get; set; }
    public DateTimeOffset? LastRun { get; set; }
    public DateTimeOffset? LastAttempt { get; set; }
    public string? LastResult { get; set; }

    public bool TryGetDailyTime(out TimeSpan t) =>
        TimeSpan.TryParseExact(DailyTime, @"hh\:mm", CultureInfo.InvariantCulture, out t) && t < TimeSpan.FromDays(1);

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        if (Mode == PolicyMode.Daily && !TryGetDailyTime(out _)) e.Add("Daily time must be HH:mm, e.g. 03:00.");
        if (Mode == PolicyMode.EveryHours && IntervalHours is < 1 or > 24 * 30) e.Add("Interval must be 1–720 hours.");
        if (Rules.StoppedContainerMinDays < 1) e.Add("Automatic runs need stopped containers to be at least 1 day old.");
        if (Rules.UnusedImageMinDays < 1) e.Add("Automatic runs need unused images to be at least 1 day old.");
        return e;
    }

    public string Describe() =>
        (Mode == PolicyMode.Daily ? $"Every day at {DailyTime}" : $"Every {IntervalHours} h") + ": " + Rules;
}

public sealed class NotificationSettings
{
    public bool Enabled { get; set; } = true;
    public bool PolicyResults { get; set; } = true;
    public bool DiskThresholds { get; set; } = true;
    public bool EngineProblems { get; set; } = true;
    public bool ShrinkSuggestion { get; set; } = true;
}
