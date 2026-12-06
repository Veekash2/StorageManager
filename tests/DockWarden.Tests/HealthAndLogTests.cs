using DockWarden.Core.Disk;
using DockWarden.Core.Docker;
using DockWarden.Core.Logging;
using DockWarden.Core.Monitoring;
using DockWarden.Core.Process;
using DockWarden.Core.Settings;

namespace DockWarden.Tests;

public class HealthEvaluatorTests
{
    private static readonly AppSettings S = new() { GreenBelowGb = 40, RedAboveGb = 80, HostFreeWarnGb = 20, ShrinkSuggestGb = 20 };
    private const long GB = 1_000_000_000L;

    [Theory]
    [InlineData(39, HealthLevel.Green)]
    [InlineData(40, HealthLevel.Amber)]
    [InlineData(80, HealthLevel.Amber)]
    [InlineData(81, HealthLevel.Red)]
    public void Vhdx_thresholds(long gb, HealthLevel expected) =>
        Assert.Equal(expected, HealthEvaluator.VhdxLevel(gb * GB, S));

    [Fact]
    public void Unknown_vhdx() => Assert.Equal(HealthLevel.Unknown, HealthEvaluator.VhdxLevel(null, S));

    [Theory]
    [InlineData(50, HealthLevel.Green)]
    [InlineData(19, HealthLevel.Amber)]
    [InlineData(9, HealthLevel.Red)]
    public void Host_free_thresholds(long gb, HealthLevel expected) =>
        Assert.Equal(expected, HealthEvaluator.HostFreeLevel(gb * GB, S));

    [Fact]
    public void Low_host_space_raises_but_never_lowers_overall()
    {
        Assert.Equal(HealthLevel.Red, HealthEvaluator.Overall(Snap(vhdxGb: 30, freeGb: 5), S));
        Assert.Equal(HealthLevel.Red, HealthEvaluator.Overall(Snap(vhdxGb: 120, freeGb: 500), S));
        Assert.Equal(HealthLevel.Amber, HealthEvaluator.Overall(Snap(vhdxGb: 30, freeGb: 15), S));
    }

    [Fact]
    public void Shrink_suggested_when_slack_exceeds_threshold()
    {
        Assert.True(HealthEvaluator.SuggestShrink(Snap(vhdxGb: 120, freeGb: 39, usedGb: 64), S));
        Assert.False(HealthEvaluator.SuggestShrink(Snap(vhdxGb: 70, freeGb: 39, usedGb: 64), S));
        Assert.False(HealthEvaluator.SuggestShrink(Snap(vhdxGb: 120, freeGb: 39, usedGb: null), S)); // engine down: unknown
    }

    [Fact]
    public void Tooltip_fits_windows_limit()
    {
        var t = HealthEvaluator.Tooltip(Snap(120, 39, 64) with
        {
            Engine = new EngineStatus(EngineState.Error, null, new string('x', 500)),
        });
        Assert.True(t.Length <= 127);
    }

    private static MonitorSnapshot Snap(long vhdxGb, long freeGb, long? usedGb = 10) => new(
        DateTimeOffset.Now,
        new EngineStatus(EngineState.Running, "29.7.2", ""),
        TimeSpan.Zero,
        new VhdxInfo(@"C:\x.vhdx", vhdxGb * GB, vhdxGb * GB, DateTime.Now),
        new DriveSpace(@"C:\", freeGb * GB, 1000 * GB),
        usedGb is null ? null : new DiskUsageSummary([new DiskUsageRow("Images", 1, 1, usedGb.Value * GB, 0)]),
        [], [], [], []);
}

public class SettingsTests
{
    [Fact]
    public void Defaults_are_valid() => Assert.Empty(new AppSettings().Validate());

    [Fact]
    public void Red_must_be_above_green() =>
        Assert.NotEmpty(new AppSettings { GreenBelowGb = 80, RedAboveGb = 40 }.Validate());
}

public sealed class AppLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dockwarden-tests-" + Guid.NewGuid().ToString("N"));
    private DateTimeOffset _now = new(2026, 12, 6, 10, 0, 0, TimeSpan.FromHours(2));

    [Fact]
    public void Problems_are_written_and_read_back()
    {
        var log = new AppLog(_dir, () => _now);
        log.Problem("engine", "Engine state Running -> NotResponding", "docker version timed out");
        var read = log.ReadRecentProblems(TimeSpan.FromDays(1));
        Assert.Single(read);
        Assert.Equal("engine", read[0].Source);
        Assert.Contains("NotResponding", File.ReadAllText(Path.Combine(_dir, "activity-20261206.log")));
    }

    [Fact]
    public void Repeats_are_suppressed_then_counted()
    {
        var log = new AppLog(_dir, () => _now);
        Assert.True(log.Problem("cli", "docker version: exit code 1"));
        _now = _now.AddMinutes(2);
        Assert.False(log.Problem("cli", "docker version: exit code 1"));
        _now = _now.AddMinutes(2);
        Assert.False(log.Problem("cli", "docker version: exit code 1"));
        _now = _now.AddMinutes(31);
        Assert.True(log.Problem("cli", "docker version: exit code 1"));

        var read = log.ReadRecentProblems(TimeSpan.FromDays(1));
        Assert.Equal(2, read.Count);
        Assert.Equal(3, read[0].Repeats); // newest entry carries the 2 suppressed repeats + itself
    }

    [Fact]
    public async Task Logging_runner_records_timeouts_and_failures()
    {
        var log = new AppLog(_dir, () => _now);
        var fake = new FakeRunner()
            .On("version", CommandResult.Timeout())
            .On("system df", CommandResult.Fail(1, "Error response from daemon: boom"))
            .On("image ls", CommandResult.Ok("{}"));
        var runner = new LoggingCommandRunner(fake, log);

        await runner.RunAsync("docker", ["version"], TimeSpan.FromSeconds(10));
        await runner.RunAsync("docker", ["system", "df"], TimeSpan.FromSeconds(10));
        await runner.RunAsync("docker", ["image", "ls"], TimeSpan.FromSeconds(10));

        var problems = log.ReadRecentProblems(TimeSpan.FromDays(1));
        Assert.Equal(2, problems.Count);
        Assert.Contains(problems, p => p.Message.Contains("timed out after 10s"));
        Assert.Contains(problems, p => p.Detail?.Contains("boom") == true);
    }

    [Fact]
    public void Describe_drops_long_id_lists() =>
        Assert.Equal("docker container inspect",
            LoggingCommandRunner.Describe(@"C:\x\docker.exe", ["container", "inspect", new string('a', 64), new string('b', 64)]));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}

public class DesktopLogScannerTests
{
    private static readonly DateTimeOffset Since = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Picks_errors_skips_noise_and_groups_repeats()
    {
        (string, string)[] lines =
        [
            ("com.docker.backend.exe.log", "[2026-12-06T10:07:25.002405200Z][com.docker.backend.exe.ipc] (0f0be326) 89bd708c-ErrorReportAPI S<-C Docker-Desktop/4.87.0 POST /track"),
            ("com.docker.backend.exe.log", "[2026-12-06T10:07:25.003408800Z][com.docker.backend.exe.analytics.tracker] sending event: eventErrorDialog 9e52cd0f-d954-495c-81f8-6a197a14e8ff"),
            ("com.docker.backend.exe.log", "[2026-12-06T10:07:26.000000000Z][com.docker.backend.exe.analytics.tracker] sending event: eventErrorDialog 11111111-d954-495c-81f8-6a197a14e8ff"),
            ("com.docker.backend.exe.log", "[2026-12-06T10:08:00.100Z][com.docker.backend.exe.wsl] wsl --shutdown failed: exit status 1"),
            ("com.docker.backend.exe.log", "[2026-12-06T10:09:00.100Z][com.docker.backend.exe.ipc] GET /ping (1.2ms): OK"),
            ("com.docker.backend.exe.log", "[2026-12-05T10:09:00.100Z][com.docker.backend.exe.wsl] old error before window"),
            ("monitor.log", "not a docker log line with error"),
        ];

        var found = DockerDesktopLogScanner.Filter(lines, Since);

        Assert.Equal(2, found.Count);
        Assert.Equal("com.docker.backend.exe.wsl", found[0].Component); // newest first
        var dialog = found.Single(f => f.Message.Contains("eventErrorDialog"));
        Assert.Equal(2, dialog.Count);
    }
}
