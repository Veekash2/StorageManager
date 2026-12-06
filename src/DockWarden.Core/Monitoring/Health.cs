using DockWarden.Core.Disk;
using DockWarden.Core.Docker;
using DockWarden.Core.Settings;
using DockWarden.Core.Util;

namespace DockWarden.Core.Monitoring;

public enum HealthLevel { Unknown, Green, Amber, Red }

public sealed record MonitorSnapshot(
    DateTimeOffset TakenAt,
    EngineStatus Engine,
    TimeSpan? EngineStateDuration,
    VhdxInfo? Vhdx,
    DriveSpace? HostDrive,
    DiskUsageSummary? Usage,
    IReadOnlyList<ImageInfo> Images,
    IReadOnlyList<ContainerInfo> Containers,
    IReadOnlyList<DesktopLogFinding> DesktopLogFindings,
    IReadOnlyList<string> Warnings)
{
    public long? DockerUsedBytes => Usage?.TotalBytes;

    /// <summary>Space a shrink could give back: file on disk minus what Docker says it uses.</summary>
    public long? ShrinkableBytes =>
        Vhdx is null || Usage is null ? null : Math.Max(0, Vhdx.SizeOnDisk - Usage.TotalBytes);
}

public static class HealthEvaluator
{
    public static HealthLevel VhdxLevel(long? vhdxBytes, AppSettings s)
    {
        if (vhdxBytes is null) return HealthLevel.Unknown;
        if (vhdxBytes < ByteSize.FromGb(s.GreenBelowGb)) return HealthLevel.Green;
        if (vhdxBytes > ByteSize.FromGb(s.RedAboveGb)) return HealthLevel.Red;
        return HealthLevel.Amber;
    }

    public static HealthLevel HostFreeLevel(long? freeBytes, AppSettings s)
    {
        if (freeBytes is null || s.HostFreeWarnGb <= 0) return HealthLevel.Green;
        if (freeBytes < ByteSize.FromGb(s.HostFreeWarnGb / 2)) return HealthLevel.Red;
        if (freeBytes < ByteSize.FromGb(s.HostFreeWarnGb)) return HealthLevel.Amber;
        return HealthLevel.Green;
    }

    /// <summary>Tray colour: the vhdx size level, raised (never lowered) by low host free space.</summary>
    public static HealthLevel Overall(MonitorSnapshot snap, AppSettings s)
    {
        var vhdx = VhdxLevel(snap.Vhdx?.SizeOnDisk, s);
        var host = HostFreeLevel(snap.HostDrive?.FreeBytes, s);
        if (vhdx == HealthLevel.Unknown) return host == HealthLevel.Green ? HealthLevel.Unknown : host;
        return (HealthLevel)Math.Max((int)vhdx, (int)host);
    }

    public static bool SuggestShrink(MonitorSnapshot snap, AppSettings s) =>
        snap.ShrinkableBytes is { } gap && gap >= ByteSize.FromGb(s.ShrinkSuggestGb);

    /// <summary>Tray tooltips are capped at 127 characters by Windows.</summary>
    public static string Tooltip(MonitorSnapshot snap)
    {
        var parts = new List<string> { "DockWarden" };
        parts.Add(snap.Vhdx is null ? "vhdx: not found" : $"vhdx {ByteSize.FormatGb(snap.Vhdx.SizeOnDisk)}");
        if (snap.DockerUsedBytes is { } used) parts.Add($"used {ByteSize.FormatGb(used)}");
        if (snap.HostDrive is { } d) parts.Add($"{d.Root.TrimEnd('\\')} free {ByteSize.FormatGb(d.FreeBytes)}");
        parts.Add("engine: " + snap.Engine.Label);
        var text = string.Join(" · ", parts);
        return text.Length <= 127 ? text : text[..126] + "…";
    }
}
