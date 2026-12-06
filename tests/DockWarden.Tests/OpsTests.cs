using DockWarden.Core.Docker;
using DockWarden.Core.Logging;
using DockWarden.Core.Ops;
using DockWarden.Core.Process;

namespace DockWarden.Tests;

/// <summary>Records what repair/shrink would do to the machine. Time only moves on Delay.</summary>
internal sealed class FakeOps : ISystemOps
{
    public DateTimeOffset Now { get; private set; } = new(2026, 12, 6, 12, 0, 0, TimeSpan.FromHours(2));
    public List<string> Actions { get; } = [];
    public HashSet<string> Dirs { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Processes { get; } = ["Docker Desktop (1)", "com.docker.backend (2)"];
    public IReadOnlyList<string> KillFailures { get; set; } = [];
    public int LockedChecks { get; set; }
    public Queue<long> Lengths { get; } = new();

    public IReadOnlyList<string> FindDockerProcesses() => Processes.ToList();
    public Task<IReadOnlyList<string>> KillDockerProcessesAsync(TimeSpan wait, CancellationToken ct)
    {
        Actions.Add("kill");
        Processes.Clear();
        return Task.FromResult(KillFailures);
    }
    public bool DirectoryExists(string path) => Dirs.Contains(path);
    public void RenameDirectory(string from, string to)
    {
        Actions.Add($"rename {Path.GetFileName(from)} -> {Path.GetFileName(to)}");
        Dirs.Remove(from);
        Dirs.Add(to);
    }
    public bool FileExists(string path) => Files.Contains(path);
    public bool IsFileLocked(string path) => LockedChecks-- > 0;
    public long FileLength(string path) => Lengths.Count > 1 ? Lengths.Dequeue() : Lengths.Peek();
    public void StartDetached(string exe) => Actions.Add("start " + Path.GetFileName(exe));
    public Task Delay(TimeSpan t, CancellationToken ct) { Now += t; return Task.CompletedTask; }
}

public sealed class RepairServiceTests : IDisposable
{
    private const string DockerDir = @"C:\Users\me\AppData\Local\Docker";
    private const string Exe = @"C:\Program Files\Docker\Docker\Docker Desktop.exe";
    private readonly string _logDir = Path.Combine(Path.GetTempPath(), "dw-repair-" + Guid.NewGuid().ToString("N"));

    private (RepairService, FakeOps, FakeRunner) Make(bool engineComesUp = true)
    {
        var ops = new FakeOps();
        ops.Dirs.Add(Path.Combine(DockerDir, "run"));
        ops.Dirs.Add(Path.Combine(DockerDir, "docker-secrets-engine"));
        ops.Files.Add(Exe);
        var runner = new FakeRunner()
            .On("--shutdown", CommandResult.Ok(""))
            .On("ps -q", engineComesUp ? CommandResult.Ok("") : CommandResult.Fail(1, Fixtures.PipeMissingError));
        var docker = new DockerCli(runner, "docker", () => true);
        var svc = new RepairService(ops, new WslCli(runner), docker, new AppLog(_logDir), DockerDir, Exe);
        return (svc, ops, runner);
    }

    [Fact]
    public async Task Runs_the_five_steps_in_order_and_renames_never_deletes()
    {
        var (svc, ops, runner) = Make();
        var updates = new List<StepUpdate>();
        var result = await svc.RunAsync(new SyncProgress<StepUpdate>(updates.Add));

        Assert.True(result.EngineUp);
        Assert.Equal(
        [
            "kill",
            "rename run -> run.stale-20261206-120000",
            "rename docker-secrets-engine -> docker-secrets-engine.stale-20261206-120000",
            "start Docker Desktop.exe",
        ], ops.Actions);
        Assert.Equal(2, result.Renamed.Count);
        Assert.Contains("--shutdown", runner.Calls);
        // wsl --shutdown happens before the renames: renaming while WSL runs is what fails.
        Assert.All(Enumerable.Range(0, 5), i => Assert.Contains(updates, u => u.Index == i && u.Status == StepStatus.Done));
    }

    [Fact]
    public async Task Existing_stale_name_gets_a_suffix()
    {
        var (svc, ops, _) = Make();
        ops.Dirs.Add(Path.Combine(DockerDir, "run.stale-20261206-120000"));
        await svc.RunAsync(null);
        Assert.Contains("rename run -> run.stale-20261206-120000-2", ops.Actions);
    }

    [Fact]
    public async Task Missing_state_folder_is_fine()
    {
        var (svc, ops, _) = Make();
        ops.Dirs.Clear();
        var r = await svc.RunAsync(null);
        Assert.True(r.EngineUp);
        Assert.DoesNotContain(ops.Actions, a => a.StartsWith("rename"));
    }

    [Fact]
    public async Task Wsl_shutdown_failure_stops_before_renaming_or_starting()
    {
        var ops = new FakeOps();
        ops.Dirs.Add(Path.Combine(DockerDir, "run"));
        ops.Files.Add(Exe);
        var runner = new FakeRunner().On("--shutdown", CommandResult.Timeout());
        var svc = new RepairService(ops, new WslCli(runner), new DockerCli(runner, "docker", () => true), new AppLog(_logDir), DockerDir, Exe);

        var r = await svc.RunAsync(null);

        Assert.False(r.EngineUp);
        Assert.Equal(["kill"], ops.Actions);
        Assert.Contains("wsl --shutdown failed", r.Summary);
    }

    [Fact]
    public async Task Engine_that_never_answers_times_out_without_blocking()
    {
        var (svc, ops, runner) = Make(engineComesUp: false);
        var r = await svc.RunAsync(null);
        Assert.False(r.EngineUp);
        Assert.True(runner.Calls.Count(c => c == "ps -q") > 10); // polled repeatedly, every 3 (fake) seconds
        Assert.True(r.Duration >= TimeSpan.FromMinutes(4));
    }

    [Fact]
    public async Task Problems_are_logged()
    {
        var (svc, _, _) = Make(engineComesUp: false);
        await svc.RunAsync(null);
        var problems = new AppLog(_logDir).ReadRecentProblems(TimeSpan.FromDays(1));
        Assert.Contains(problems, p => p.Source == "repair" && p.Message.Contains("Wait for the engine"));
    }

    public void Dispose() { try { Directory.Delete(_logDir, true); } catch (IOException) { } }
}

public sealed class ShrinkServiceTests : IDisposable
{
    private const string Vhdx = @"C:\Users\me\AppData\Local\Docker\wsl\disk\docker_data.vhdx";
    private const string Exe = @"C:\Program Files\Docker\Docker\Docker Desktop.exe";
    private readonly string _logDir = Path.Combine(Path.GetTempPath(), "dw-shrink-" + Guid.NewGuid().ToString("N"));
    private int _compactCalls;

    private (ShrinkService, FakeOps, FakeRunner) Make(string runningContainers = "", bool compactOk = true)
    {
        var ops = new FakeOps();
        ops.Files.Add(Vhdx);
        ops.Files.Add(Exe);
        ops.Lengths.Enqueue(129_000_000_000);
        ops.Lengths.Enqueue(77_000_000_000);
        var runner = new FakeRunner()
            .On("ps --format", CommandResult.Ok(runningContainers))
            .On("desktop stop", CommandResult.Ok(""))
            .On("--list --running", CommandResult.Ok("Ubuntu\ndocker-desktop\n"))
            .On("--shutdown", CommandResult.Ok(""))
            .On("ps -q", CommandResult.Ok(""));
        var svc = new ShrinkService(ops, new WslCli(runner), new DockerCli(runner, "docker", () => true), new AppLog(_logDir), Exe,
            (_, _) =>
            {
                _compactCalls++;
                ops.Actions.Add("compact");
                return Task.FromResult(new HelperResult(compactOk, "Optimize-VHD -Mode Full", compactOk ? 0 : 1, compactOk ? "" : "boom"));
            });
        return (svc, ops, runner);
    }

    [Fact]
    public async Task Preflight_refuses_while_containers_run()
    {
        var (svc, _, _) = Make("zola-db-1\nzola-api-1");
        var pre = await svc.PreflightAsync(Vhdx, EngineState.Running);
        Assert.False(pre.CanRun);
        Assert.Equal(["zola-db-1", "zola-api-1"], pre.RunningContainers);
        Assert.Equal(["Ubuntu", "docker-desktop"], pre.RunningDistros);
    }

    [Theory]
    [InlineData(EngineState.NotResponding)]
    [InlineData(EngineState.Starting)]
    [InlineData(EngineState.Error)]
    public async Task Preflight_refuses_when_running_containers_cannot_be_ruled_out(EngineState state)
    {
        var (svc, _, _) = Make();
        Assert.False((await svc.PreflightAsync(Vhdx, state)).CanRun);
    }

    [Fact]
    public async Task Preflight_allows_when_docker_is_not_running() =>
        Assert.True((await Make().Item1.PreflightAsync(Vhdx, EngineState.NotRunning)).CanRun);

    [Fact]
    public async Task Run_rechecks_and_aborts_if_a_container_started_meanwhile()
    {
        var (svc, ops, _) = Make("late-starter");
        var r = await svc.RunAsync(Vhdx, restartDocker: true, null);
        Assert.False(r.Success);
        Assert.Equal(0, _compactCalls);
        Assert.DoesNotContain("kill", ops.Actions);
    }

    [Fact]
    public async Task Full_run_stops_shuts_down_waits_compacts_measures_restarts()
    {
        var (svc, ops, runner) = Make();
        ops.LockedChecks = 2; // vhdx still attached for a couple of checks after wsl --shutdown
        var r = await svc.RunAsync(Vhdx, restartDocker: true, null);

        Assert.True(r.Success);
        Assert.Equal(129_000_000_000, r.SizeBefore);
        Assert.Equal(77_000_000_000, r.SizeAfter);
        Assert.Equal(52_000_000_000, r.Recovered);
        Assert.True(r.EngineBackUp);
        Assert.Equal(["kill", "compact", "start Docker Desktop.exe"], ops.Actions);
        var shutdownAt = runner.Calls.IndexOf("--shutdown");
        Assert.True(shutdownAt > runner.Calls.IndexOf("desktop stop"));
        var log = File.ReadAllText(Directory.GetFiles(_logDir, "cleanup-*.log").Single());
        Assert.Contains("SHRINK done: vhdx 129.0 GB → 77.0 GB, recovered 52.0 GB".Replace(".", System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator), log);
    }

    [Fact]
    public async Task Gives_up_if_disk_stays_locked()
    {
        var (svc, ops, _) = Make();
        ops.LockedChecks = int.MaxValue;
        var r = await svc.RunAsync(Vhdx, restartDocker: true, null);
        Assert.False(r.Success);
        Assert.Equal(0, _compactCalls);
    }

    [Fact]
    public async Task Compaction_failure_still_restarts_docker_when_asked()
    {
        var (svc, ops, _) = Make(compactOk: false);
        var r = await svc.RunAsync(Vhdx, restartDocker: true, null);
        Assert.False(r.Success);
        Assert.Contains("start Docker Desktop.exe", ops.Actions);
    }

    public void Dispose() { try { Directory.Delete(_logDir, true); } catch (IOException) { } }
}

public sealed class ShrinkHelperTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "dw-helper-" + Guid.NewGuid().ToString("N"));
    private const string Vhdx = @"C:\Users\me\AppData\Local\Docker\wsl\disk\docker_data.vhdx";

    [Fact]
    public async Task Uses_hyperv_when_it_works()
    {
        var runner = new FakeRunner().On("-NoProfile", CommandResult.Ok(""));
        var r = await new ShrinkHelper(runner, _tmp).CompactAsync(Vhdx);
        Assert.True(r.Success);
        Assert.Equal("Optimize-VHD -Mode Full", r.Method);
        Assert.DoesNotContain(runner.Calls, c => c.StartsWith("/s"));
    }

    [Fact]
    public async Task Falls_back_to_diskpart_and_reports_success()
    {
        var runner = new FakeRunner()
            .On("-NoProfile", CommandResult.Fail(1, "The term 'Mount-VHD' is not recognized"))
            .On("/s", CommandResult.Ok("DiskPart successfully compacted the virtual disk file."));
        var r = await new ShrinkHelper(runner, _tmp).CompactAsync(Vhdx);
        Assert.True(r.Success);
        Assert.Equal("diskpart compact vdisk", r.Method);
        Assert.Single(runner.Calls, c => c.StartsWith("/s")); // no extra detach needed
    }

    [Fact]
    public async Task Failed_diskpart_compact_always_detaches()
    {
        var runner = new FakeRunner()
            .On("-NoProfile", CommandResult.Fail(1, "no hyper-v"))
            .On("/s", CommandResult.Fail(1, "Virtual Disk Service error"));
        var r = await new ShrinkHelper(runner, _tmp).CompactAsync(Vhdx);
        Assert.False(r.Success);
        Assert.Equal(2, runner.Calls.Count(c => c.StartsWith("/s"))); // compact, then detach
    }

    [Fact]
    public void Hyperv_script_mounts_readonly_and_always_dismounts()
    {
        var s = ShrinkHelper.HyperVScript(Vhdx);
        Assert.Contains("Mount-VHD -Path", s);
        Assert.Contains("-ReadOnly", s);
        Assert.Contains("finally { Dismount-VHD", s);
        Assert.Contains("-Mode Full", s);
    }

    [Fact]
    public void Diskpart_script_matches_the_manual_procedure() =>
        Assert.Equal($"select vdisk file=\"{Vhdx}\"\r\nattach vdisk readonly\r\ncompact vdisk\r\ndetach vdisk\r\nexit\r\n",
            ShrinkHelper.DiskpartCompactScript(Vhdx));

    [Theory]
    [InlineData(@"relative\x.vhdx")]
    [InlineData(@"C:\x\file.txt")]
    [InlineData("C:\\x\\a\".vhdx")]
    public async Task Refuses_odd_paths(string path)
    {
        var runner = new FakeRunner();
        var r = await new ShrinkHelper(runner, _tmp).CompactAsync(path);
        Assert.False(r.Success);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public void Result_round_trips_as_json()
    {
        var r = new HelperResult(true, "diskpart compact vdisk", 0, "ok");
        Assert.Equal(r, HelperResult.FromJson(r.ToJson()));
    }

    public void Dispose() { try { Directory.Delete(_tmp, true); } catch (IOException) { } }
}

public sealed class StaleFolderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dw-stale-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("run.stale-20261103082659", true)]
    [InlineData("run.broken-083543.stale-20261103083350", true)]
    [InlineData("run.stale2.broken-155206.stale-20261103083350", true)]
    [InlineData("docker-secrets-engine.stale-20261206-120000", true)]
    [InlineData("run", false)]
    [InlineData("docker-secrets-engine", false)]
    [InlineData("wsl", false)]
    [InlineData("log", false)]
    [InlineData("runner.stale", false)]
    public void Recognises_only_repair_leftovers(string name, bool expected) =>
        Assert.Equal(expected, StaleFolders.IsStaleName(name));

    [Fact]
    public void Keeps_newest_three_and_never_touches_live_folders()
    {
        Directory.CreateDirectory(Path.Combine(_root, "run"));
        Directory.CreateDirectory(Path.Combine(_root, "wsl"));
        for (var i = 0; i < 6; i++)
        {
            var d = Directory.CreateDirectory(Path.Combine(_root, $"run.stale-2026110{i}"));
            File.WriteAllText(Path.Combine(d.FullName, "x"), "data");
            d.LastWriteTime = new DateTime(2026, 11, 1 + i);
        }

        var all = StaleFolders.Find(_root);
        Assert.Equal(6, all.Count);
        var doomed = StaleFolders.SelectForDeletion(all, 3);
        Assert.Equal(["run.stale-20261102", "run.stale-20261101", "run.stale-20261100"], doomed.Select(d => d.Name));

        var (n, _, errors) = StaleFolders.Delete(doomed, _root, new AppLog(Path.Combine(_root, "logs")));
        Assert.Equal(3, n);
        Assert.Empty(errors);
        Assert.True(Directory.Exists(Path.Combine(_root, "run")));
        Assert.True(Directory.Exists(Path.Combine(_root, "wsl")));
        Assert.Equal(3, StaleFolders.Find(_root).Count);
    }

    [Fact]
    public void Delete_refuses_paths_outside_the_docker_folder()
    {
        var outside = Directory.CreateDirectory(Path.Combine(_root, "elsewhere", "run.stale-1"));
        var (n, _, errors) = StaleFolders.Delete([new StaleFolder(outside.FullName, outside.Name, DateTime.Now, 0)],
            Path.Combine(_root, "docker"), new AppLog(Path.Combine(_root, "logs")));
        Assert.Equal(0, n);
        Assert.Single(errors);
        Assert.True(outside.Exists);
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }
}

public class WslConfigTests
{
    private const string Current = "[wsl2]\nmemory=12GB\nprocessors=14\nswap=8GB\n\n[experimental]\nautoMemoryReclaim=gradual\n";

    [Fact]
    public void Reads_values()
    {
        var c = WslConfig.Parse(Current);
        Assert.Equal("12GB", c.Get("wsl2", "memory"));
        Assert.Equal("gradual", c.Get("experimental", "autoMemoryReclaim"));
        Assert.Null(c.Get("wsl2", "defaultVhdSize"));
    }

    [Fact]
    public void Edits_in_place_and_keeps_everything_else()
    {
        var c = WslConfig.Parse("# my comment\n" + Current + "[network]\nfoo=bar\n");
        c.Set("wsl2", "memory", "16GB");
        c.Set("wsl2", "defaultVhdSize", "200GB");
        c.Set("experimental", "sparseVhd", "true");
        Assert.Equal(
            "# my comment\r\n[wsl2]\r\nmemory=16GB\r\nprocessors=14\r\nswap=8GB\r\ndefaultVhdSize=200GB\r\n\r\n" +
            "[experimental]\r\nautoMemoryReclaim=gradual\r\nsparseVhd=true\r\n[network]\r\nfoo=bar\r\n",
            c.ToText());
    }

    [Fact]
    public void Empty_value_removes_the_key()
    {
        var c = WslConfig.Parse(Current);
        c.Set("wsl2", "swap", null);
        Assert.Null(c.Get("wsl2", "swap"));
        Assert.Contains("processors=14", c.ToText());
    }

    [Fact]
    public void Adds_a_missing_section()
    {
        var c = WslConfig.Parse("[wsl2]\nmemory=8GB\n");
        c.Set("experimental", "sparseVhd", "true");
        Assert.Equal("[wsl2]\r\nmemory=8GB\r\n\r\n[experimental]\r\nsparseVhd=true\r\n", c.ToText());
    }

    [Fact]
    public void Unchanged_round_trip()
    {
        var text = Current.ReplaceLineEndings("\r\n");
        Assert.Equal(text, WslConfig.Parse(text).ToText());
    }

    [Theory]
    [InlineData("12GB", true)]
    [InlineData("512MB", true)]
    [InlineData("1.5GB", true)]
    [InlineData("", true)]
    [InlineData("12", false)]
    [InlineData("lots", false)]
    public void Validates_sizes(string v, bool ok) => Assert.Equal(ok, WslConfig.IsSize(v));

    [Fact]
    public void Save_backs_up_first()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dw-wslcfg-" + Guid.NewGuid().ToString("N")));
        try
        {
            var path = Path.Combine(dir.FullName, ".wslconfig");
            File.WriteAllText(path, Current);
            var backup = new WslConfigFile(path, new AppLog(Path.Combine(dir.FullName, "logs"))).Save("[wsl2]\r\nmemory=16GB\r\n");
            Assert.NotNull(backup);
            Assert.Equal(Current, File.ReadAllText(backup!));
            Assert.Equal("[wsl2]\r\nmemory=16GB\r\n", File.ReadAllText(path));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Distro_list_parsing_handles_nuls_and_empty_message()
    {
        Assert.Equal(["Ubuntu", "docker-desktop"], WslCli.ParseDistroList("U\0b\0u\0n\0t\0u\0\r\ndocker-desktop\r\n"));
        Assert.Empty(WslCli.ParseDistroList("There are no running distributions.\r\n"));
    }
}

/// <summary>IProgress that reports synchronously (Progress&lt;T&gt; posts to a sync context).</summary>
internal sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
