using DockWarden.Core.Process;

namespace DockWarden.Core.Ops;

/// <summary>wsl.exe calls, each with a timeout. ProcessRunner sets WSL_UTF8=1 so output is readable.</summary>
public sealed class WslCli(ICommandRunner runner)
{
    public static string Exe => Path.Combine(Environment.SystemDirectory, "wsl.exe");

    public Task<CommandResult> ShutdownAsync(CancellationToken ct = default) =>
        runner.RunAsync(Exe, ["--shutdown"], TimeSpan.FromSeconds(90), ct);

    /// <summary>Names of running distros, e.g. ["Ubuntu", "docker-desktop"]. Empty if none or wsl fails.</summary>
    public async Task<IReadOnlyList<string>> RunningDistrosAsync(CancellationToken ct = default)
    {
        var r = await runner.RunAsync(Exe, ["--list", "--running", "--quiet"], TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        return r.Succeeded ? ParseDistroList(r.StdOut) : [];
    }

    /// <summary>
    /// Drops the WSL kernel's file cache (page cache only: "echo 1"). Nothing stops; Docker and containers keep running.
    /// All distros share one kernel, so one call frees cache for the whole WSL VM; Windows gets the memory back as WSL reports it free.
    /// </summary>
    public Task<CommandResult> DropPageCacheAsync(string distro, CancellationToken ct = default) =>
        runner.RunAsync(Exe, ["-d", distro, "-u", "root", "-e", "sh", "-c", "sync; echo 1 > /proc/sys/vm/drop_caches"], TimeSpan.FromSeconds(60), ct);

    public static IReadOnlyList<string> ParseDistroList(string stdout) =>
        stdout.Replace("\0", "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.Length > 0 && !l.Contains("no running distributions", StringComparison.OrdinalIgnoreCase)
                        && !l.Contains("There are no", StringComparison.OrdinalIgnoreCase))
            .ToList();
}
