using DockWarden.Core.Process;

namespace DockWarden.Core.Docker;

public sealed class DockerQueryException(string message) : Exception(message);

/// <summary>
/// Read-only docker queries for stage 1. Every call goes through <see cref="ICommandRunner"/> with a timeout.
/// Deliberately uses the CLI, not the API socket.
/// </summary>
public sealed class DockerCli(ICommandRunner runner, string dockerExe, Func<bool> isDockerDesktopRunning)
{
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan DfTimeout = TimeSpan.FromSeconds(90);
    private const int InspectBatch = 40;

    public async Task<EngineStatus> GetEngineStatusAsync(CancellationToken ct = default)
    {
        var r = await runner.RunAsync(dockerExe, ["version", "--format", "{{.Server.Version}}"], ProbeTimeout, ct)
            .ConfigureAwait(false);
        return DockerOutputParser.ClassifyEngine(r, isDockerDesktopRunning());
    }

    public async Task<DiskUsageSummary> GetSystemDfAsync(CancellationToken ct = default)
    {
        var r = await Run(["system", "df", "--format", "{{json .}}"], DfTimeout, ct).ConfigureAwait(false);
        return DockerOutputParser.ParseSystemDf(r.StdOut);
    }

    public async Task<IReadOnlyList<ImageInfo>> GetImagesAsync(CancellationToken ct = default)
    {
        var r = await Run(["image", "ls", "-a", "--no-trunc", "--format", "{{json .}}"], QueryTimeout, ct)
            .ConfigureAwait(false);
        return DockerOutputParser.ParseImages(r.StdOut);
    }

    public async Task<IReadOnlyList<ContainerInfo>> GetContainersAsync(CancellationToken ct = default)
    {
        var ids = await Run(["ps", "-a", "-q", "--no-trunc"], QueryTimeout, ct).ConfigureAwait(false);
        var all = ids.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = new List<ContainerInfo>();
        foreach (var batch in all.Chunk(InspectBatch))
        {
            var r = await runner.RunAsync(dockerExe, ["container", "inspect", .. batch], QueryTimeout, ct)
                .ConfigureAwait(false);
            // A container removed between `ps` and `inspect` makes the batch exit 1 but still prints the rest.
            if (r.TimedOut) throw new DockerQueryException("docker container inspect timed out");
            result.AddRange(DockerOutputParser.ParseContainerInspect(r.StdOut));
        }
        return result;
    }

    /// <summary>Names of running containers, or null if the engine did not answer.</summary>
    public async Task<IReadOnlyList<string>?> GetRunningContainerNamesAsync(CancellationToken ct = default)
    {
        var r = await runner.RunAsync(dockerExe, ["ps", "--format", "{{.Names}}"], ProbeTimeout, ct).ConfigureAwait(false);
        return r.Succeeded
            ? r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : null;
    }

    /// <summary>True once `docker ps` answers.</summary>
    public async Task<bool> PingAsync(CancellationToken ct = default) =>
        (await runner.RunAsync(dockerExe, ["ps", "-q"], ProbeTimeout, ct).ConfigureAwait(false)).Succeeded;

    /// <summary>Graceful quit through Docker Desktop's own CLI (newer versions). Failure is fine; processes get stopped after.</summary>
    public Task<CommandResult> DesktopStopAsync(CancellationToken ct = default) =>
        runner.RunAsync(dockerExe, ["desktop", "stop"], TimeSpan.FromSeconds(90), ct);

    public async Task<IReadOnlySet<string>> GetDanglingImageIdsAsync(CancellationToken ct = default)
    {
        // Excludes intermediate build layers, which `image ls -a` also shows as <none>.
        var r = await Run(["image", "ls", "--filter", "dangling=true", "-q", "--no-trunc"], QueryTimeout, ct).ConfigureAwait(false);
        return r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
    }

    public async Task<IReadOnlyList<VolumeInfo>> GetVolumesAsync(CancellationToken ct = default)
    {
        var r = await Run(["system", "df", "-v", "--format", "json"], TimeSpan.FromSeconds(150), ct).ConfigureAwait(false);
        return DockerOutputParser.ParseVolumesFromDfVerbose(r.StdOut);
    }

    private string? _pruneFlag;

    /// <summary>Newer buildx replaced --keep-storage with --max-used-space; ask the installed CLI which it has.</summary>
    public async Task<string?> GetBuilderPruneFlagAsync(CancellationToken ct = default)
    {
        if (_pruneFlag is not null) return _pruneFlag;
        var r = await runner.RunAsync(dockerExe, ["builder", "prune", "--help"], QueryTimeout, ct).ConfigureAwait(false);
        var help = r.StdOut + r.StdErr;
        _pruneFlag = help.Contains("--max-used-space") ? "--max-used-space"
                   : help.Contains("--keep-storage") ? "--keep-storage"
                   : null;
        return _pruneFlag;
    }

    /// <summary>`docker compose -p name -f a.yml -f b.yml config --images`. Null when compose cannot read the project.</summary>
    public async Task<IReadOnlyList<string>?> GetComposeImagesAsync(string? project, IReadOnlyList<string> files, CancellationToken ct = default)
    {
        var args = new List<string> { "compose" };
        if (project is not null) { args.Add("-p"); args.Add(project); }
        foreach (var f in files) { args.Add("-f"); args.Add(f); }
        args.Add("config");
        args.Add("--images");
        var r = await runner.RunAsync(dockerExe, args, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        if (!r.Succeeded) return null;
        return r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public async Task<IReadOnlyList<string>> GetContainersUsingVolumeAsync(string volume, CancellationToken ct = default)
    {
        var r = await Run(["ps", "-a", "-q", "--no-trunc", "--filter", "volume=" + volume], QueryTimeout, ct).ConfigureAwait(false);
        return r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>The only path to a state-changing docker command. <see cref="Cleanup.CommandGuard"/> vets it first.</summary>
    public Task<CommandResult> RunGuardedAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct = default)
    {
        Cleanup.CommandGuard.EnsureAllowed(args);
        return runner.RunAsync(dockerExe, args, timeout, ct);
    }

    private async Task<CommandResult> Run(string[] args, TimeSpan timeout, CancellationToken ct)
    {
        var r = await runner.RunAsync(dockerExe, args, timeout, ct).ConfigureAwait(false);
        if (!r.Succeeded)
        {
            var why = r.TimedOut ? "timed out" : r.ExecutableNotFound ? "not found" : $"exit {r.ExitCode}: {r.StdErr.Trim()}";
            throw new DockerQueryException($"docker {string.Join(' ', args.Take(2))} {why}");
        }
        return r;
    }
}
