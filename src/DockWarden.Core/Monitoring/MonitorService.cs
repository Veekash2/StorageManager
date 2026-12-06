using DockWarden.Core.Disk;
using DockWarden.Core.Docker;
using DockWarden.Core.Logging;
using DockWarden.Core.Settings;

namespace DockWarden.Core.Monitoring;

/// <summary>
/// Takes read-only snapshots. Never runs two refreshes at once; every docker call has a timeout;
/// docker queries are skipped when the engine is not usable. Engine state changes and stuck starts
/// are written to the problem log.
/// </summary>
public sealed class MonitorService(DockerCli docker, AppLog log, Func<AppSettings> settings)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private EngineState? _lastState;
    private DateTimeOffset _stateSince = DateTimeOffset.Now;
    private bool _stuckLogged;
    private DateTimeOffset _desktopLogCursor = DateTimeOffset.Now.AddHours(-24);
    private readonly Dictionary<string, DesktopLogFinding> _desktopFindings = new();

    public MonitorSnapshot? Last { get; private set; }

    /// <summary>Returns null if a refresh is already running.</summary>
    public async Task<MonitorSnapshot?> RefreshAsync(CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false)) return null;
        try
        {
            var s = settings();
            var warnings = new List<string>();

            // File-system work off the caller's thread.
            var (vhdx, drive) = await Task.Run(() =>
            {
                var path = VhdxLocator.Locate(AppPaths.LocalAppData, s.VhdxPathOverride);
                var info = VhdxLocator.Read(path);
                return (info, VhdxLocator.ReadDrive(info?.Path));
            }, ct).ConfigureAwait(false);
            if (vhdx is null) warnings.Add("Docker data vhdx not found. Set the path in Settings.");

            var engine = await docker.GetEngineStatusAsync(ct).ConfigureAwait(false);
            var now = DateTimeOffset.Now;
            TrackEngine(engine, now, s);

            DiskUsageSummary? usage = null;
            IReadOnlyList<ImageInfo> images = [];
            IReadOnlyList<ContainerInfo> containers = [];
            if (engine.IsUsable)
            {
                var dfTask = Capture(docker.GetSystemDfAsync(ct), "docker system df", warnings);
                var imgTask = Capture(docker.GetImagesAsync(ct), "docker image ls", warnings);
                var ctrTask = Capture(docker.GetContainersAsync(ct), "docker container inspect", warnings);
                await Task.WhenAll(dfTask, imgTask, ctrTask).ConfigureAwait(false);
                usage = dfTask.Result;
                images = imgTask.Result ?? [];
                containers = ctrTask.Result ?? [];
            }
            else
            {
                warnings.Add($"Engine {engine.Label.ToLowerInvariant()}: Docker usage not available. {engine.Detail}");
            }

            var findings = s.ScanDockerDesktopLogs
                ? await Task.Run(() => ScanDesktopLogs(now), ct).ConfigureAwait(false)
                : (IReadOnlyList<DesktopLogFinding>)[];

            var snap = new MonitorSnapshot(now, engine, now - _stateSince, vhdx, drive, usage,
                images, containers, findings, warnings);
            Last = snap;
            return snap;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void TrackEngine(EngineStatus engine, DateTimeOffset now, AppSettings s)
    {
        if (_lastState != engine.State)
        {
            var from = _lastState?.ToString() ?? "(app start)";
            var msg = $"Engine state {from} -> {engine.State}";
            if (engine.State is EngineState.Running)
                log.Info("engine", msg + $" ({engine.ServerVersion})");
            else
                log.Problem("engine", msg, engine.Detail);
            _lastState = engine.State;
            _stateSince = now;
            _stuckLogged = false;
        }
        else if (engine.State is EngineState.Starting or EngineState.NotResponding && !_stuckLogged &&
                 now - _stateSince >= TimeSpan.FromMinutes(s.StuckStartingMinutes))
        {
            log.Problem("engine",
                $"Engine stuck in {engine.State} for {(now - _stateSince).TotalMinutes:0} min: repair likely needed",
                engine.Detail);
            _stuckLogged = true;
        }
    }

    private IReadOnlyList<DesktopLogFinding> ScanDesktopLogs(DateTimeOffset now)
    {
        // Each refresh only looks at lines newer than the last scan; findings accumulate for 24h.
        var fresh = DockerDesktopLogScanner.Scan(AppPaths.DockerDesktopLogDir, _desktopLogCursor);
        _desktopLogCursor = now;
        foreach (var f in fresh)
        {
            var key = f.Component + "|" + f.Message;
            if (_desktopFindings.TryGetValue(key, out var old))
                _desktopFindings[key] = f with { Count = old.Count + f.Count };
            else
            {
                _desktopFindings[key] = f;
                if (f.Message.Contains("eventErrorDialog", StringComparison.OrdinalIgnoreCase))
                    log.Problem("docker-desktop", "Docker Desktop showed an error dialog", $"{f.File}: {f.Message}");
            }
        }
        foreach (var stale in _desktopFindings.Where(kv => kv.Value.Time < now.AddHours(-24)).Select(kv => kv.Key).ToList())
            _desktopFindings.Remove(stale);
        return _desktopFindings.Values.OrderByDescending(f => f.Time).ToList();
    }

    private async Task<T?> Capture<T>(Task<T> task, string what, List<string> warnings) where T : class
    {
        try
        {
            return await task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DockerQueryException or System.Text.Json.JsonException)
        {
            lock (warnings) warnings.Add($"{what} failed: {ex.Message}");
            log.Problem("monitor", $"{what} failed", ex.Message);
            return null;
        }
    }
}
