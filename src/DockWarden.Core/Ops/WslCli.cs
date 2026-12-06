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

    public static IReadOnlyList<string> ParseDistroList(string stdout) =>
        stdout.Replace("\0", "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.Length > 0 && !l.Contains("no running distributions", StringComparison.OrdinalIgnoreCase)
                        && !l.Contains("There are no", StringComparison.OrdinalIgnoreCase))
            .ToList();
}
