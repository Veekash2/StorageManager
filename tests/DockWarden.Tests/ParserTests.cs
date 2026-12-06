using System.Globalization;
using DockWarden.Core.Docker;
using DockWarden.Core.Process;
using DockWarden.Core.Util;

namespace DockWarden.Tests;

public class ByteSizeTests
{
    [Theory]
    [InlineData("0B", 0L)]
    [InlineData("512MB", 512_000_000L)]
    [InlineData("1.84GB", 1_840_000_000L)]
    [InlineData("18.42GB (61%)", 18_420_000_000L)]
    [InlineData("12.5kB", 12_500L)]
    [InlineData("1KB", 1_000L)]
    [InlineData("2GiB", 2_147_483_648L)]
    [InlineData("1.5TB", 1_500_000_000_000L)]
    public void Parses_docker_sizes(string text, long expected)
    {
        Assert.True(ByteSize.TryParse(text, out var bytes));
        Assert.Equal(expected, bytes);
    }

    [Theory]
    [InlineData("N/A")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("12 parsecs")]
    public void Rejects_non_sizes(string? text) => Assert.False(ByteSize.TryParse(text, out _));

    [Fact]
    public void Parsing_ignores_a_comma_decimal_culture()
    {
        var old = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("en-ZA"); // ',' decimal separator, as on this machine
            Assert.True(ByteSize.TryParse("3.25GB", out var bytes));
            Assert.Equal(3_250_000_000L, bytes);
        }
        finally { CultureInfo.CurrentCulture = old; }
    }
}

public class EngineClassificationTests
{
    [Fact]
    public void Server_version_means_running() =>
        Assert.Equal(EngineState.Running, DockerOutputParser.ClassifyEngine(CommandResult.Ok("29.7.2\n"), true).State);

    [Fact]
    public void Timeout_means_not_responding() =>
        Assert.Equal(EngineState.NotResponding, DockerOutputParser.ClassifyEngine(CommandResult.Timeout(), true).State);

    [Fact]
    public void Missing_pipe_without_desktop_means_not_running() =>
        Assert.Equal(EngineState.NotRunning,
            DockerOutputParser.ClassifyEngine(CommandResult.Fail(1, Fixtures.PipeMissingError), dockerDesktopProcessRunning: false).State);

    [Fact]
    public void Missing_pipe_with_desktop_up_means_starting() =>
        Assert.Equal(EngineState.Starting,
            DockerOutputParser.ClassifyEngine(CommandResult.Fail(1, Fixtures.PipeMissingError), dockerDesktopProcessRunning: true).State);

    [Fact]
    public void Missing_cli() =>
        Assert.Equal(EngineState.CliMissing, DockerOutputParser.ClassifyEngine(CommandResult.NotFound("nope"), false).State);

    [Fact]
    public void Unknown_failure_keeps_the_message()
    {
        var s = DockerOutputParser.ClassifyEngine(CommandResult.Fail(1, "permission denied\nmore"), true);
        Assert.Equal(EngineState.Error, s.State);
        Assert.Equal("permission denied", s.Detail);
    }
}

public class DockerOutputParserTests
{
    [Fact]
    public void System_df_rows()
    {
        var df = DockerOutputParser.ParseSystemDf(Fixtures.SystemDf);
        Assert.Equal(4, df.Rows.Count);
        var cache = df.Get("Build Cache")!;
        Assert.Equal(24_900_000_000L, cache.SizeBytes);
        Assert.Equal(22_750_000_000L, cache.ReclaimableBytes);
        Assert.Equal(611, cache.TotalCount);
        Assert.Equal(30_100_000_000L + 512_400_000L + 8_400_000_000L + 24_900_000_000L, df.TotalBytes);
    }

    [Fact]
    public void System_df_skips_garbage_lines()
    {
        var df = DockerOutputParser.ParseSystemDf("WARNING: something\n\n" + Fixtures.SystemDf + "\n{not json");
        Assert.Equal(4, df.Rows.Count);
    }

    [Fact]
    public void Images_merge_tags_by_id_and_flag_dangling()
    {
        var images = DockerOutputParser.ParseImages(Fixtures.ImageLs);
        Assert.Equal(3, images.Count);

        var api = images[0];
        Assert.Equal(["zola/api:latest", "zola/api:build-412"], api.Tags);
        Assert.Equal(1_840_000_000L, api.SizeBytes);
        Assert.Equal("aaaaaaaaaaaa", api.ShortId);
        Assert.False(api.IsDangling);

        Assert.True(images[1].IsDangling);
        Assert.Equal("<none>:<none>", images[1].DisplayName);
    }

    [Fact]
    public void Image_created_timestamp_keeps_offset()
    {
        var images = DockerOutputParser.ParseImages(Fixtures.ImageLs);
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 9, 12, 44, TimeSpan.FromHours(2)), images[0].Created);
        Assert.Equal(new DateTimeOffset(2026, 9, 14, 8, 0, 0, TimeSpan.FromHours(-5)), images[2].Created);
    }

    [Fact]
    public void Container_inspect_reads_state_labels_and_times()
    {
        var cs = DockerOutputParser.ParseContainerInspect(Fixtures.ContainerInspect);
        Assert.Equal(3, cs.Count);

        var db = cs[0];
        Assert.True(db.IsRunning);
        Assert.Equal("zola-db-1", db.Name);
        Assert.Equal("zola", db.ComposeProject);
        Assert.Equal("db", db.ComposeService);
        Assert.Null(db.FinishedAt); // docker's zero time
        Assert.Null(db.StoppedFor(DateTimeOffset.UtcNow));

        var old = cs[1];
        Assert.False(old.IsRunning);
        Assert.Null(old.ComposeProject); // "Labels": null
        Assert.Equal(new DateTimeOffset(2026, 11, 26, 12, 30, 0, TimeSpan.Zero).AddTicks(9876543), old.FinishedAt);
        var now = new DateTimeOffset(2026, 12, 6, 12, 31, 0, TimeSpan.Zero);
        Assert.Equal(10, Math.Floor(old.StoppedFor(now)!.Value.TotalDays));
    }

    [Fact]
    public void Never_started_container_counts_from_created()
    {
        var c = DockerOutputParser.ParseContainerInspect(Fixtures.ContainerInspect)[2];
        var now = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(TimeSpan.FromDays(5), c.StoppedFor(now));
    }

    [Fact]
    public void Empty_inspect_output_is_empty_list() =>
        Assert.Empty(DockerOutputParser.ParseContainerInspect(""));
}

public class DockerCliTests
{
    [Fact]
    public async Task Containers_are_inspected_in_batches()
    {
        var ids = string.Join('\n', Enumerable.Range(0, 95).Select(i => i.ToString("x64")));
        var runner = new FakeRunner()
            .On("ps -a -q", CommandResult.Ok(ids))
            .On("container inspect", CommandResult.Ok("[]"));
        var cli = new DockerCli(runner, "docker", () => true);

        await cli.GetContainersAsync();

        Assert.Equal(3, runner.Calls.Count(c => c.StartsWith("container inspect")));
    }

    [Fact]
    public async Task Failed_query_throws_with_reason()
    {
        var runner = new FakeRunner().On("system df", CommandResult.Timeout());
        var cli = new DockerCli(runner, "docker", () => true);
        var ex = await Assert.ThrowsAsync<DockerQueryException>(() => cli.GetSystemDfAsync());
        Assert.Contains("timed out", ex.Message);
    }
}
