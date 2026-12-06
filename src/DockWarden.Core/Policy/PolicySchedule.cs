namespace DockWarden.Core.Policy;

/// <summary>
/// When the policy runs. A slot missed while the PC was off runs once on the next check (no pile-up).
/// After a skipped attempt (engine down, another operation running) it retries every 30 minutes.
/// </summary>
public static class PolicySchedule
{
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(30);

    public static DateTimeOffset? NextRun(ScheduleSettings p, DateTimeOffset now, TimeZoneInfo? zone = null)
    {
        if (!p.Enabled) return null;
        zone ??= TimeZoneInfo.Local;
        var baseline = p.LastRun ?? p.EnabledAt ?? now;

        if (p.Mode == PolicyMode.EveryHours)
            return baseline + TimeSpan.FromHours(Math.Max(1, p.IntervalHours));

        if (!p.TryGetDailyTime(out var time)) return null;
        var local = TimeZoneInfo.ConvertTime(baseline, zone);
        var candidate = AtLocal(local.Date + time, zone);
        if (candidate <= baseline) candidate = AtLocal(local.Date.AddDays(1) + time, zone);
        return candidate;
    }

    public static bool IsDue(ScheduleSettings p, DateTimeOffset now, TimeZoneInfo? zone = null)
    {
        if (NextRun(p, now, zone) is not { } next || next > now) return false;
        // Don't hammer: one attempt per slot, then at most every RetryDelay.
        return p.LastAttempt is null || p.LastAttempt < next || now - p.LastAttempt >= RetryDelay;
    }

    private static DateTimeOffset AtLocal(DateTime localWallClock, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(localWallClock, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(unspecified)) unspecified = unspecified.AddHours(1); // skipped by DST
        return new DateTimeOffset(unspecified, zone.GetUtcOffset(unspecified));
    }
}
