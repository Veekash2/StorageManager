using DockWarden.Core.Docker;
using DockWarden.Core.Logging;

namespace DockWarden.Core.Ops;

public sealed record RepairResult(bool EngineUp, TimeSpan Duration, IReadOnlyList<string> Renamed, string Summary);

/// <summary>
/// The repair that has worked every time:
///   1. stop every "Docker Desktop", "com.docker.*" and "vpnkit*" process
///   2. wsl --shutdown
///   3. rename %LOCALAPPDATA%\Docker\run and \docker-secrets-engine to &lt;name&gt;.stale-&lt;timestamp&gt; (rename, never delete)
///   4. start Docker Desktop.exe
///   5. poll `docker ps` until it answers (async; nothing blocks)
/// </summary>
public sealed class RepairService(ISystemOps ops, WslCli wsl, DockerCli docker, AppLog log, string dockerLocalDir, string dockerDesktopExe)
{
    public static readonly string[] Steps =
    [
        "Stop Docker Desktop processes",
        "wsl --shutdown",
        "Rename stale state folders",
        "Start Docker Desktop",
        "Wait for the engine (docker ps)",
    ];

    public static readonly string[] StateFolders = ["run", "docker-secrets-engine"];

    public TimeSpan EngineWaitLimit { get; init; } = TimeSpan.FromMinutes(4);

    public async Task<RepairResult> RunAsync(IProgress<StepUpdate>? progress, CancellationToken ct = default)
    {
        var start = ops.Now;
        var renamed = new List<string>();
        log.Info("repair", "Repair started");
        void Report(int i, StepStatus s, string d)
        {
            progress?.Report(new StepUpdate(i, Steps[i], s, d));
            var line = $"[{i + 1}/{Steps.Length}] {Steps[i]}: {s} {d}".TrimEnd();
            if (s is StepStatus.Failed) log.Problem("repair", line);
            else if (s is not StepStatus.Running) log.Info("repair", line);
        }

        // 1. processes
        Report(0, StepStatus.Running, "");
        var found = ops.FindDockerProcesses();
        var failed = await ops.KillDockerProcessesAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        Report(0, failed.Count == 0 ? StepStatus.Done : StepStatus.Warning,
            failed.Count == 0 ? $"{found.Count} stopped" : $"{found.Count - failed.Count} stopped; could not stop: {string.Join("; ", failed)}");

        // 2. wsl --shutdown
        Report(1, StepStatus.Running, "");
        var w = await wsl.ShutdownAsync(ct).ConfigureAwait(false);
        if (!w.Succeeded)
        {
            var why = w.TimedOut ? "timed out" : w.ExecutableNotFound ? "wsl.exe not found" : $"exit {w.ExitCode}: {w.StdErr.Trim()}";
            Report(1, StepStatus.Failed, why);
            return Finish(false, start, renamed, "wsl --shutdown failed; Docker Desktop was not restarted. A reboot may be needed.");
        }
        Report(1, StepStatus.Done, "");

        // 3. rename (never delete)
        Report(2, StepStatus.Running, "");
        var stamp = ops.Now.ToString("yyyyMMdd-HHmmss");
        var notes = new List<string>();
        foreach (var name in StateFolders)
        {
            var from = Path.Combine(dockerLocalDir, name);
            if (!ops.DirectoryExists(from)) { notes.Add($"{name}: not present"); continue; }
            var to = UniqueTarget(Path.Combine(dockerLocalDir, $"{name}.stale-{stamp}"));
            try
            {
                ops.RenameDirectory(from, to);
                renamed.Add(to);
                notes.Add($"{name} → {Path.GetFileName(to)}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Report(2, StepStatus.Failed, $"{name}: {ex.Message}");
                return Finish(false, start, renamed, $"Could not rename {name}. Something still holds it; try again or reboot.");
            }
        }
        Report(2, StepStatus.Done, string.Join("; ", notes));

        // 4. start
        Report(3, StepStatus.Running, "");
        if (!ops.FileExists(dockerDesktopExe))
        {
            Report(3, StepStatus.Failed, dockerDesktopExe + " not found");
            return Finish(false, start, renamed, "Docker Desktop.exe not found.");
        }
        ops.StartDetached(dockerDesktopExe);
        Report(3, StepStatus.Done, "launched");

        // 5. poll
        Report(4, StepStatus.Running, "");
        var (up, waited) = await EngineWaiter.WaitAsync(docker, ops, EngineWaitLimit,
            t => progress?.Report(new StepUpdate(4, Steps[4], StepStatus.Running, $"{t.TotalSeconds:0}s…")), ct).ConfigureAwait(false);
        Report(4, up ? StepStatus.Done : StepStatus.Failed, up ? $"answered after {waited.TotalSeconds:0}s" : $"no answer after {waited.TotalMinutes:0.#} min");
        return Finish(up, start, renamed, up ? "Docker is back." : "Docker Desktop was started but the engine has not answered yet.");
    }

    private string UniqueTarget(string path)
    {
        var p = path;
        for (var i = 2; ops.DirectoryExists(p); i++) p = $"{path}-{i}";
        return p;
    }

    private RepairResult Finish(bool up, DateTimeOffset start, List<string> renamed, string summary)
    {
        var d = ops.Now - start;
        log.Info("repair", $"Repair finished in {d.TotalSeconds:0}s: {summary}");
        return new RepairResult(up, d, renamed, summary);
    }
}
