using DockWarden.Core.Docker;
using DockWarden.Core.Monitoring;
using DockWarden.Core.Settings;
using DockWarden.Core.Util;

namespace DockWarden.Core.Policy;

public enum NoticeKind { DiskRed, HostLow, ShrinkSuggested, EngineStuck }

public sealed record Notice(NoticeKind Kind, string Title, string Text);

/// <summary>
/// Decides which notifications a new snapshot deserves. Each fires once per episode
/// (when the condition starts), and the shrink suggestion at most once a day.
/// </summary>
public sealed class NoticeTracker
{
    private bool _red, _hostLow, _stuck;
    private DateTimeOffset? _lastShrinkNotice;

    public IReadOnlyList<Notice> Evaluate(MonitorSnapshot snap, AppSettings s)
    {
        var n = s.Notifications;
        var list = new List<Notice>();
        if (!n.Enabled) return list;

        var red = HealthEvaluator.VhdxLevel(snap.Vhdx?.SizeOnDisk, s) == HealthLevel.Red;
        if (red && !_red && n.DiskThresholds)
            list.Add(new(NoticeKind.DiskRed, "Docker disk is large",
                $"The vhdx is {ByteSize.FormatGb(snap.Vhdx!.SizeOnDisk)} (red above {s.RedAboveGb:0} GB)."));
        _red = red;

        var low = HealthEvaluator.HostFreeLevel(snap.HostDrive?.FreeBytes, s) != HealthLevel.Green;
        if (low && !_hostLow && n.DiskThresholds)
            list.Add(new(NoticeKind.HostLow, "Low disk space",
                $"Only {ByteSize.FormatGb(snap.HostDrive!.FreeBytes)} free on {snap.HostDrive.Root}."));
        _hostLow = low;

        if (HealthEvaluator.SuggestShrink(snap, s) && n.ShrinkSuggestion &&
            (_lastShrinkNotice is null || snap.TakenAt - _lastShrinkNotice >= TimeSpan.FromDays(1)))
        {
            list.Add(new(NoticeKind.ShrinkSuggested, "Docker disk can be shrunk",
                $"About {ByteSize.FormatGb(snap.ShrinkableBytes!.Value)} could go back to Windows. Click to open Shrink disk."));
            _lastShrinkNotice = snap.TakenAt;
        }

        var stuck = snap.Engine.State == EngineState.NotResponding ||
                    (snap.Engine.State == EngineState.Starting && snap.EngineStateDuration >= TimeSpan.FromMinutes(s.StuckStartingMinutes));
        if (stuck && !_stuck && n.EngineProblems)
            list.Add(new(NoticeKind.EngineStuck, "Docker engine not responding",
                snap.Engine.State == EngineState.NotResponding
                    ? "`docker version` timed out. Click to open Repair."
                    : $"Docker Desktop has been starting for {snap.EngineStateDuration?.TotalMinutes:0} min. Click to open Repair."));
        _stuck = stuck;

        return list;
    }
}
