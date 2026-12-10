namespace DockWarden.Core.Memory;

/// <summary>One process as read from the system process list (no handle needed).</summary>
public sealed record ProcessMem(int Pid, string Name, long WorkingSet, long Private, int SessionId);

/// <summary>Whole-machine memory, bytes.</summary>
public sealed record SystemMem(long Total, long Available, long Cached, long CommitTotal, long CommitLimit, long Compressed)
{
    public long InUse => Math.Max(0, Total - Available);
    public double InUsePercent => Total > 0 ? 100.0 * InUse / Total : 0;
}

public enum AppKind { Normal, WslVm, Compression, Protected, Self }

/// <summary>All processes with the same name, e.g. every chrome.exe, as one row.</summary>
public sealed record AppMem(string Name, AppKind Kind, IReadOnlyList<int> Pids, long WorkingSet, long Private)
{
    public int Count => Pids.Count;

    /// <summary>Trim (empty working set) is harmless for any process we can open; close/end only for ordinary apps.</summary>
    public bool CanTrim => Kind is AppKind.Normal or AppKind.WslVm;
    public bool CanClose => Kind == AppKind.Normal;

    public string Note => Kind switch
    {
        AppKind.WslVm => "Docker / WSL virtual machine: use \"Free WSL RAM\" or cap it in WSL limits",
        AppKind.Compression => "Windows compressed memory store",
        AppKind.Protected => "Windows: never closed",
        AppKind.Self => "DockWarden",
        _ => "",
    };
}

public static class MemoryGrouping
{
    /// <summary>
    /// Processes that are never offered for closing or ending: the kernel, session and logon processes, services hosts,
    /// security and the desktop shell. Ending any of these can crash or log off Windows.
    /// </summary>
    private static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idle", "System", "Secure System", "Registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "LsaIso",
        "svchost", "dwm", "fontdrvhost", "sihost", "ctfmon", "explorer", "spoolsv", "audiodg", "WmiPrvSE", "conhost",
        "MsMpEng", "NisSrv", "SecurityHealthService", "SecurityHealthSystray", "MpDefenderCoreService", "SgrmBroker",
        "StartMenuExperienceHost", "ShellExperienceHost", "SearchHost", "TextInputHost", "RuntimeBroker", "taskhostw",
        "dllhost", "ApplicationFrameHost", "LogonUI", "userinit", "WUDFHost", "vmcompute", "vmms", "wslservice",
    };

    private static readonly HashSet<string> WslNames = new(StringComparer.OrdinalIgnoreCase) { "vmmem", "VmmemWSL", "vmwp" };

    public static AppKind KindOf(ProcessMem p, int selfPid)
    {
        if (p.Pid == selfPid || p.Name.StartsWith("DockWarden", StringComparison.OrdinalIgnoreCase)) return AppKind.Self;
        if (p.Name.Equals("Memory Compression", StringComparison.OrdinalIgnoreCase)) return AppKind.Compression;
        if (WslNames.Contains(p.Name)) return AppKind.WslVm;
        if (p.Pid is 0 or 4 || p.SessionId == 0 || ProtectedNames.Contains(p.Name)) return AppKind.Protected; // session 0 = services
        return AppKind.Normal;
    }

    /// <summary>Groups by name (and kind, so a protected copy never merges with a closable one), largest in RAM first.</summary>
    public static IReadOnlyList<AppMem> Group(IEnumerable<ProcessMem> processes, int selfPid) =>
        processes
            .GroupBy(p => (Name: p.Name, Kind: KindOf(p, selfPid)), new NameKindComparer())
            .Select(g => new AppMem(g.First().Name, g.Key.Kind, g.Select(p => p.Pid).OrderBy(x => x).ToList(),
                g.Sum(p => p.WorkingSet), g.Sum(p => p.Private)))
            .OrderByDescending(a => a.WorkingSet)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private sealed class NameKindComparer : IEqualityComparer<(string Name, AppKind Kind)>
    {
        public bool Equals((string Name, AppKind Kind) a, (string Name, AppKind Kind) b) =>
            a.Kind == b.Kind && string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Name, AppKind Kind) k) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(k.Name), k.Kind);
    }

    /// <summary>Picks the WSL distro to drop caches in: Docker's own if running (all distros share one kernel), else the first running.</summary>
    public static string? DistroForCacheDrop(IReadOnlyList<string> running) =>
        running.FirstOrDefault(d => d.Equals("docker-desktop", StringComparison.OrdinalIgnoreCase)) ?? running.FirstOrDefault();
}
