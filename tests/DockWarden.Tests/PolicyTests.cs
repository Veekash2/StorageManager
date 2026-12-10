using DockWarden.Core.Cleanup;
using DockWarden.Core.Disk;
using DockWarden.Core.Docker;
using DockWarden.Core.Logging;
using DockWarden.Core.Monitoring;
using DockWarden.Core.Policy;
using DockWarden.Core.Process;
using DockWarden.Core.Settings;

namespace DockWarden.Tests;

public class PolicyScheduleTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0, TimeSpan.Zero);

    [Fact]
    public void Off_by_default_never_due()
    {
        var p = new PolicySettings();
        Assert.False(p.Enabled);
        Assert.Null(PolicySchedule.NextRun(p, At(6, 3)));
        Assert.False(PolicySchedule.IsDue(p, At(6, 3), Utc));
    }

    [Fact]
    public void Enabling_after_todays_slot_waits_until_tomorrow()
    {
        var p = new PolicySettings { Enabled = true, DailyTime = "03:00", EnabledAt = At(6, 12) };
        Assert.Equal(At(7, 3), PolicySchedule.NextRun(p, At(6, 12), Utc));
        Assert.False(PolicySchedule.IsDue(p, At(6, 23), Utc));
        Assert.True(PolicySchedule.IsDue(p, At(7, 3), Utc));
    }

    [Fact]
    public void Enabling_before_todays_slot_runs_today()
    {
        var p = new PolicySettings { Enabled = true, DailyTime = "18:30", EnabledAt = At(6, 12) };
        Assert.Equal(At(6, 18, 30), PolicySchedule.NextRun(p, At(6, 12), Utc));
    }

    [Fact]
    public void Missed_slots_catch_up_once()
    {
        // Last ran on the 3rd; PC was off until the 6th at 09:00.
        var p = new PolicySettings { Enabled = true, DailyTime = "03:00", EnabledAt = At(1, 0), LastRun = At(3, 3) };
        Assert.True(PolicySchedule.IsDue(p, At(6, 9), Utc));
        p.LastRun = At(6, 9);
        p.LastAttempt = At(6, 9);
        Assert.False(PolicySchedule.IsDue(p, At(6, 10), Utc));
        Assert.Equal(At(7, 3), PolicySchedule.NextRun(p, At(6, 10), Utc));
    }

    [Fact]
    public void Interval_mode()
    {
        var p = new PolicySettings { Enabled = true, Mode = PolicyMode.EveryHours, IntervalHours = 6, EnabledAt = At(6, 0) };
        Assert.Equal(At(6, 6), PolicySchedule.NextRun(p, At(6, 1), Utc));
        p.LastRun = At(6, 6);
        Assert.Equal(At(6, 12), PolicySchedule.NextRun(p, At(6, 7), Utc));
    }

    [Fact]
    public void Skipped_attempt_retries_after_30_minutes_not_every_minute()
    {
        var p = new PolicySettings { Enabled = true, DailyTime = "03:00", EnabledAt = At(5, 12), LastAttempt = At(6, 3, 0) };
        Assert.False(PolicySchedule.IsDue(p, At(6, 3, 1), Utc));
        Assert.False(PolicySchedule.IsDue(p, At(6, 3, 29), Utc));
        Assert.True(PolicySchedule.IsDue(p, At(6, 3, 30), Utc));
    }

    [Fact]
    public void Validation()
    {
        Assert.Empty(new PolicySettings().Validate());
        Assert.NotEmpty(new PolicySettings { DailyTime = "25:00" }.Validate());
        Assert.NotEmpty(new PolicySettings { DailyTime = "3am" }.Validate());
        var p = new PolicySettings();
        p.Rules.StoppedContainerMinDays = 0;
        Assert.NotEmpty(p.Validate());
    }

    [Fact]
    public void Defaults_for_unattended_runs_are_conservative()
    {
        var r = new PolicySettings().Rules;
        Assert.False(r.RemoveOldUnusedImages);
        Assert.True(r.StoppedContainerMinDays >= 14);
        Assert.True(r.BuildCacheCapGb >= 20);
    }
}

public sealed class PolicyRunnerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dw-policy-" + Guid.NewGuid().ToString("N"));

    private static FakeRunner DockerWorld(bool engineUp) => new FakeRunner()
        .On("version", engineUp ? CommandResult.Ok("29.7.2") : CommandResult.Fail(1, Fixtures.PipeMissingError))
        .On("ps -a -q", CommandResult.Ok(""))
        .On("image ls --filter dangling=true", CommandResult.Ok("sha256:bbbbbbbbbbbb2222222222222222222222222222222222222222222222222222\n"))
        .On("image ls -a", CommandResult.Ok(Fixtures.ImageLs))
        .On("system df", CommandResult.Ok(Fixtures.SystemDf))
        .On("builder prune --help", CommandResult.Ok("--max-used-space bytes"))
        .On("image rm", CommandResult.Ok("Deleted"))
        .On("builder prune -f", CommandResult.Ok("Total reclaimed space: 14.9GB"));

    private PolicyRunner Make(FakeRunner fake)
    {
        var log = new AppLog(_dir);
        var docker = new DockerCli(fake, "docker", () => true);
        return new PolicyRunner(docker, new CleanupInputBuilder(docker, log), new CleanupExecutor(docker, log), log);
    }

    [Fact]
    public async Task Skips_when_engine_is_down_and_runs_nothing()
    {
        var fake = DockerWorld(engineUp: false);
        var outcome = await Make(fake).RunAsync(new PolicySettings { Enabled = true }, [], []);
        Assert.Equal(PolicyOutcomeKind.Skipped, outcome.Kind);
        Assert.DoesNotContain(fake.Calls, c => c.Contains(" rm") || c.StartsWith("builder prune -f"));
    }

    [Fact]
    public async Task Runs_the_rules_through_the_executor_and_logs_as_policy()
    {
        var fake = DockerWorld(engineUp: true);
        var outcome = await Make(fake).RunAsync(new PolicySettings { Enabled = true }, ["postgres:*"], []);

        Assert.Equal(PolicyOutcomeKind.Ran, outcome.Kind);
        Assert.Contains("image rm sha256:bbbbbbbbbbbb2222222222222222222222222222222222222222222222222222", fake.Calls); // dangling
        Assert.Contains(fake.Calls, c => c.StartsWith("builder prune -f --max-used-space 20000000000"));
        Assert.DoesNotContain(fake.Calls, c => c.Contains("postgres")); // allow-listed
        Assert.DoesNotContain(fake.Calls, c => c.Contains("zola/api")); // unused-image rule is off by default
        Assert.DoesNotContain(fake.Calls, c => c.StartsWith("volume"));
        var log = File.ReadAllText(Directory.GetFiles(_dir, "cleanup-*.log").Single());
        Assert.Contains("EXECUTE (POLICY) start", log);
    }

    [Fact]
    public async Task Nothing_to_do_when_rules_select_nothing()
    {
        var fake = DockerWorld(engineUp: true);
        var p = new PolicySettings { Enabled = true };
        p.Rules.RemoveDanglingImages = false;
        p.Rules.TrimBuildCache = false;
        var outcome = await Make(fake).RunAsync(p, [], []);
        Assert.Equal(PolicyOutcomeKind.NothingToDo, outcome.Kind);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }
}

public class NoticeTrackerTests
{
    private const long GB = 1_000_000_000L;
    private static readonly AppSettings S = new();

    private static MonitorSnapshot Snap(long vhdxGb, long freeGb, long? usedGb = 100, EngineState engine = EngineState.Running,
        TimeSpan? inState = null, DateTimeOffset? at = null) => new(
        at ?? new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero),
        new EngineStatus(engine, "29.7.2", ""), inState ?? TimeSpan.Zero,
        new VhdxInfo(@"C:\x.vhdx", vhdxGb * GB, vhdxGb * GB, DateTime.Now),
        new DriveSpace(@"C:\", freeGb * GB, 1000 * GB),
        usedGb is null ? null : new DiskUsageSummary([new DiskUsageRow("Images", 1, 1, usedGb.Value * GB, 0)]),
        [], [], [], []);

    [Fact]
    public void Red_fires_once_per_episode()
    {
        var t = new NoticeTracker();
        Assert.Contains(t.Evaluate(Snap(90, 500), S), n => n.Kind == NoticeKind.DiskRed);
        Assert.DoesNotContain(t.Evaluate(Snap(95, 500), S), n => n.Kind == NoticeKind.DiskRed);
        t.Evaluate(Snap(50, 500), S); // back to amber
        Assert.Contains(t.Evaluate(Snap(90, 500), S), n => n.Kind == NoticeKind.DiskRed);
    }

    [Fact]
    public void Shrink_suggestion_at_most_daily()
    {
        var t = new NoticeTracker();
        var day = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        Assert.Contains(t.Evaluate(Snap(129, 500, 76, at: day), S), n => n.Kind == NoticeKind.ShrinkSuggested);
        Assert.DoesNotContain(t.Evaluate(Snap(129, 500, 76, at: day.AddHours(5)), S), n => n.Kind == NoticeKind.ShrinkSuggested);
        Assert.Contains(t.Evaluate(Snap(129, 500, 76, at: day.AddDays(1)), S), n => n.Kind == NoticeKind.ShrinkSuggested);
    }

    [Fact]
    public void Engine_stuck_once_and_again_after_recovery()
    {
        var t = new NoticeTracker();
        Assert.Contains(t.Evaluate(Snap(30, 500, null, EngineState.NotResponding), S), n => n.Kind == NoticeKind.EngineStuck);
        Assert.DoesNotContain(t.Evaluate(Snap(30, 500, null, EngineState.NotResponding), S), n => n.Kind == NoticeKind.EngineStuck);
        t.Evaluate(Snap(30, 500), S);
        Assert.Contains(t.Evaluate(Snap(30, 500, null, EngineState.Starting, TimeSpan.FromMinutes(10)), S), n => n.Kind == NoticeKind.EngineStuck);
    }

    [Fact]
    public void Starting_briefly_is_not_stuck() =>
        Assert.Empty(new NoticeTracker().Evaluate(Snap(30, 500, null, EngineState.Starting, TimeSpan.FromMinutes(1)), S));

    [Fact]
    public void Master_switch_and_per_kind_switches()
    {
        var off = new AppSettings();
        off.Notifications.Enabled = false;
        Assert.Empty(new NoticeTracker().Evaluate(Snap(129, 5, 76, EngineState.NotResponding), off));

        var noDisk = new AppSettings();
        noDisk.Notifications.DiskThresholds = false;
        var notices = new NoticeTracker().Evaluate(Snap(129, 5, 76), noDisk);
        Assert.DoesNotContain(notices, n => n.Kind is NoticeKind.DiskRed or NoticeKind.HostLow);
        Assert.Contains(notices, n => n.Kind == NoticeKind.ShrinkSuggested);
    }
}

public class StartupRegistrationTests
{
    private sealed class FakeRunKey : IRunKey
    {
        public Dictionary<string, string> Values { get; } = new();
        public string? Get(string name) => Values.GetValueOrDefault(name);
        public void Set(string name, string value) => Values[name] = value;
        public void Delete(string name) => Values.Remove(name);
    }

    [Fact]
    public void Enable_disable_round_trip_with_quoted_path()
    {
        var key = new FakeRunKey();
        var s = new StartupRegistration(key, @"C:\Users\me\source\DockWarden\publish\DockWarden.exe");
        Assert.False(s.IsEnabled);
        s.Enable();
        Assert.Equal("\"C:\\Users\\me\\source\\DockWarden\\publish\\DockWarden.exe\"", key.Values["DockWarden"]);
        s.Disable();
        Assert.Empty(key.Values);
    }

    [Fact]
    public void First_run_turns_start_at_login_on_once_and_respects_a_later_off()
    {
        var key = new FakeRunKey();
        var s = new StartupRegistration(key, @"C:pp\DockWarden.exe");
        Assert.True(s.EnableByDefaultOnce(alreadyApplied: false));
        Assert.True(s.IsEnabled);
        s.Disable(); // user turns it off in Settings
        Assert.False(s.EnableByDefaultOnce(alreadyApplied: true));
        Assert.False(s.IsEnabled);
        Assert.False(new AppSettings().StartAtLoginDefaultApplied);
    }

    [Fact]
    public void Moved_exe_updates_existing_entry_only()
    {
        var key = new FakeRunKey();
        Assert.False(new StartupRegistration(key, @"C:\new\DockWarden.exe").RepairPathIfMoved()); // not enabled: nothing added
        Assert.Empty(key.Values);
        key.Values["DockWarden"] = "\"C:\\old\\DockWarden.exe\"";
        Assert.True(new StartupRegistration(key, @"C:\new\DockWarden.exe").RepairPathIfMoved());
        Assert.Equal("\"C:\\new\\DockWarden.exe\"", key.Values["DockWarden"]);
    }
}
