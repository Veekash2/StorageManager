using DockWarden.Core.Docker;
using DockWarden.Core.Logging;
using DockWarden.Core.Util;

namespace DockWarden.Core.Ops;

public sealed record ShrinkPreflight(
    bool CanRun,
    string Reason,
    IReadOnlyList<string> RunningContainers,
    IReadOnlyList<string> RunningDistros,
    long? SizeBefore);

public sealed record ShrinkResult(
    bool Success,
    long SizeBefore,
    long? SizeAfter,
    string Method,
    TimeSpan Duration,
    bool EngineBackUp,
    string Summary)
{
    public long? Recovered => SizeAfter is { } a ? Math.Max(0, SizeBefore - a) : null;
}

/// <summary>
/// Shrink the Docker data vhdx end to end. Refuses while containers are running or while the engine state
/// can't be verified. Stops Docker Desktop and ALL of WSL; only the compaction step runs elevated, through
/// <paramref name="compactElevated"/> (a UAC prompt appears at that moment).
/// </summary>
public sealed class ShrinkService(
    ISystemOps ops,
    WslCli wsl,
    DockerCli docker,
    AppLog log,
    string dockerDesktopExe,
    Func<string, CancellationToken, Task<HelperResult>> compactElevated)
{
    public static readonly string[] Steps =
    [
        "Check no containers are running",
        "Stop Docker Desktop",
        "wsl --shutdown (all distros)",
        "Wait for the disk to be released",
        "Compact the vhdx (admin)",
        "Measure",
        "Start Docker Desktop again",
    ];

    public TimeSpan EngineWaitLimit { get; init; } = TimeSpan.FromMinutes(4);
    public TimeSpan ReleaseWaitLimit { get; init; } = TimeSpan.FromSeconds(90);

    public async Task<ShrinkPreflight> PreflightAsync(string? vhdx, EngineState engine, CancellationToken ct = default)
    {
        var distros = await wsl.RunningDistrosAsync(ct).ConfigureAwait(false);
        if (vhdx is null || !ops.FileExists(vhdx))
            return new(false, "Docker data vhdx not found.", [], distros, null);
        var size = ops.FileLength(vhdx);

        switch (engine)
        {
            case EngineState.Running:
                var running = await docker.GetRunningContainerNamesAsync(ct).ConfigureAwait(false);
                if (running is null)
                    return new(false, "The engine did not answer `docker ps`, so running containers can't be ruled out. Run Repair first.", [], distros, size);
                if (running.Count > 0)
                    return new(false, $"{running.Count} container(s) are running. Stop them first (e.g. docker compose stop).", running, distros, size);
                return new(true, "No containers are running.", [], distros, size);
            case EngineState.NotRunning:
                return new(true, "Docker Desktop is not running.", [], distros, size);
            default:
                return new(false, $"Engine is {engine}: running containers can't be ruled out. Run Repair first, then shrink.", [], distros, size);
        }
    }

    public async Task<ShrinkResult> RunAsync(string vhdx, bool restartDocker, IProgress<StepUpdate>? progress, CancellationToken ct = default)
    {
        var start = ops.Now;
        var before = ops.FileLength(vhdx);
        log.Cleanup($"SHRINK start: {vhdx} is {ByteSize.FormatGb(before)}");
        void Report(int i, StepStatus s, string d)
        {
            progress?.Report(new StepUpdate(i, Steps[i], s, d));
            if (s is StepStatus.Failed) log.Problem("shrink", $"{Steps[i]}: {d}");
            else if (s is not StepStatus.Running) log.Info("shrink", $"{Steps[i]}: {s} {d}".TrimEnd());
        }
        ShrinkResult Fail(string summary, bool engineUp = false)
        {
            log.Cleanup("SHRINK aborted: " + summary);
            return new(false, before, null, "", ops.Now - start, engineUp, summary);
        }

        // 1. Re-check right before stopping anything (the preflight may be minutes old).
        Report(0, StepStatus.Running, "");
        var desktopUp = ops.FindDockerProcesses().Count > 0;
        if (desktopUp)
        {
            var running = await docker.GetRunningContainerNamesAsync(ct).ConfigureAwait(false);
            if (running is null) { Report(0, StepStatus.Failed, "engine did not answer"); return Fail("Engine did not answer; can't rule out running containers.", false); }
            if (running.Count > 0) { Report(0, StepStatus.Failed, string.Join(", ", running)); return Fail("Containers are running: " + string.Join(", ", running), true); }
        }
        Report(0, StepStatus.Done, desktopUp ? "none running" : "Docker Desktop not running");

        // 2. Stop Docker Desktop: graceful first, then the processes.
        Report(1, StepStatus.Running, "");
        if (desktopUp) await docker.DesktopStopAsync(ct).ConfigureAwait(false);
        var failed = await ops.KillDockerProcessesAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        Report(1, failed.Count == 0 ? StepStatus.Done : StepStatus.Warning, failed.Count == 0 ? "stopped" : "could not stop: " + string.Join("; ", failed));

        // 3. Shut down WSL.
        Report(2, StepStatus.Running, "");
        var w = await wsl.ShutdownAsync(ct).ConfigureAwait(false);
        if (!w.Succeeded) { Report(2, StepStatus.Failed, w.TimedOut ? "timed out" : w.StdErr.Trim()); return Fail("wsl --shutdown failed."); }
        Report(2, StepStatus.Done, "");

        // 4. The vhdx must be free before it can be attached for compaction.
        Report(3, StepStatus.Running, "");
        var waitStart = ops.Now;
        while (ops.IsFileLocked(vhdx))
        {
            if (ops.Now - waitStart > ReleaseWaitLimit)
            {
                Report(3, StepStatus.Failed, "still in use");
                return Fail("The vhdx is still in use after wsl --shutdown.");
            }
            await ops.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
        Report(3, StepStatus.Done, "");

        // 5. Elevated compaction.
        Report(4, StepStatus.Running, "waiting for the admin prompt…");
        var helper = await compactElevated(vhdx, ct).ConfigureAwait(false);
        Report(4, helper.Success ? StepStatus.Done : StepStatus.Failed, helper.Success ? helper.Method : helper.Output);

        // 6. Measure (even on failure: diskpart may have partly compacted).
        Report(5, StepStatus.Running, "");
        var after = ops.FileExists(vhdx) ? ops.FileLength(vhdx) : (long?)null;
        Report(5, StepStatus.Done, after is { } a ? $"{ByteSize.FormatGb(before)} → {ByteSize.FormatGb(a)}" : "file missing!");

        // 7. Restart.
        var engineUp = false;
        if (restartDocker)
        {
            Report(6, StepStatus.Running, "");
            if (ops.FileExists(dockerDesktopExe))
            {
                ops.StartDetached(dockerDesktopExe);
                (engineUp, var waited) = await EngineWaiter.WaitAsync(docker, ops, EngineWaitLimit,
                    t => progress?.Report(new StepUpdate(6, Steps[6], StepStatus.Running, $"{t.TotalSeconds:0}s…")), ct).ConfigureAwait(false);
                Report(6, engineUp ? StepStatus.Done : StepStatus.Warning, engineUp ? $"engine answered after {waited.TotalSeconds:0}s" : "engine not answering yet; try Repair");
            }
            else Report(6, StepStatus.Failed, "Docker Desktop.exe not found");
        }
        else Report(6, StepStatus.Skipped, "left stopped");

        var result = new ShrinkResult(helper.Success, before, after, helper.Method, ops.Now - start, engineUp,
            helper.Success
                ? $"vhdx {ByteSize.FormatGb(before)} → {ByteSize.FormatGb(after ?? before)}, recovered {ByteSize.FormatGb(Math.Max(0, before - (after ?? before)))}"
                : "Compaction failed: " + helper.Output);
        log.Cleanup($"SHRINK {(result.Success ? "done" : "FAILED")}: {result.Summary} ({result.Method}, {result.Duration.TotalMinutes:0.0} min)");
        return result;
    }
}
