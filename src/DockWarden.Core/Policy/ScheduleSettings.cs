using System.Globalization;

namespace DockWarden.Core.Policy;

/// <summary>On/off, when, and run history for anything DockWarden does on a schedule. Off by default.</summary>
public abstract class ScheduleSettings
{
    public bool Enabled { get; set; } = false;
    public PolicyMode Mode { get; set; } = PolicyMode.Daily;
    /// <summary>Local time of day for <see cref="PolicyMode.Daily"/>, "HH:mm".</summary>
    public string DailyTime { get; set; } = "03:00";
    public int IntervalHours { get; set; } = 24;

    public DateTimeOffset? EnabledAt { get; set; }
    public DateTimeOffset? LastRun { get; set; }
    public DateTimeOffset? LastAttempt { get; set; }
    public string? LastResult { get; set; }

    public bool TryGetDailyTime(out TimeSpan t) =>
        TimeSpan.TryParseExact(DailyTime, @"hh\:mm", CultureInfo.InvariantCulture, out t) && t < TimeSpan.FromDays(1);

    protected List<string> ValidateSchedule()
    {
        var e = new List<string>();
        if (Mode == PolicyMode.Daily && !TryGetDailyTime(out _)) e.Add("Daily time must be HH:mm, e.g. 03:00.");
        if (Mode == PolicyMode.EveryHours && IntervalHours is < 1 or > 24 * 30) e.Add("Interval must be 1–720 hours.");
        return e;
    }

    public string DescribeWhen() => Mode == PolicyMode.Daily ? $"Every day at {DailyTime}" : $"Every {IntervalHours} h";
}
