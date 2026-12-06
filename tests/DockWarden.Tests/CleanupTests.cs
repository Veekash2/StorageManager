using DockWarden.Core.Cleanup;
using DockWarden.Core.Docker;
using DockWarden.Core.Logging;
using DockWarden.Core.Process;

namespace DockWarden.Tests;

/// <summary>Builders for a small fake docker world.</summary>
internal static class World
{
    public static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    public static ImageInfo Img(string id, int ageDays, long sizeMb = 100, params string[] tags) =>
        new("sha256:" + id.PadRight(64, '0'), tags, sizeMb * 1_000_000, Now.AddDays(-ageDays));

    public static ContainerInfo Ctr(string name, ImageInfo image, bool running = false, int stoppedDays = 30,
        string? project = null, string? configFile = null, params string[] volumes)
    {
        var labels = new Dictionary<string, string>();
        if (project is not null) labels[ContainerInfo.ComposeProjectLabel] = project;
        if (configFile is not null) labels[ContainerInfo.ComposeConfigFilesLabel] = configFile;
        return new ContainerInfo(
            Id: name.PadRight(64, 'c'), Name: name, ImageId: image.Id,
            ImageRef: image.Tags.FirstOrDefault() ?? image.Id,
            Status: running ? "running" : "exited", IsRunning: running,
            Created: Now.AddDays(-stoppedDays - 1),
            FinishedAt: running ? null : Now.AddDays(-stoppedDays),
            Labels: labels, VolumeNames: volumes);
    }

    public static CleanupInput Input(
        IEnumerable<ContainerInfo> containers,
        IEnumerable<ImageInfo> images,
        IEnumerable<ImageInfo>? dangling = null,
        ComposeInfo? compose = null,
        DiskUsageRow? cache = null,
        string? flag = "--max-used-space") =>
        new(Now, containers.ToList(), images.ToList(),
            (dangling ?? []).Select(i => i.Id).ToHashSet(),
            compose ?? ComposeInfo.Empty, cache, flag);

    public static CleanupOptions AllOn() => new()
    {
        RemoveStoppedContainers = true, StoppedContainerMinDays = 7,
        RemoveDanglingImages = true,
        RemoveOldUnusedImages = true, UnusedImageMinDays = 30,
        TrimBuildCache = true, BuildCacheCapGb = 10,
    };
}

public class CleanupPlannerTests
{
    private static CleanupPlan Plan(CleanupInput input, CleanupOptions? o = null, params string[] allow) =>
        CleanupPlanner.Plan(input, o ?? World.AllOn(), allow);

    // ---- containers ----------------------------------------------------------------------

    [Fact]
    public void Running_containers_are_never_selected_or_listed()
    {
        var img = World.Img("a", 100, tags: "app:1");
        var plan = Plan(World.Input([World.Ctr("web", img, running: true)], [img]));
        Assert.DoesNotContain(plan.Items, i => i.Kind == CleanupKind.Container);
        Assert.Contains(plan.Protected, p => p.Kind == CleanupKind.Image && p.Reason.Contains("running container web"));
    }

    [Fact]
    public void Stopped_container_selected_only_after_min_days()
    {
        var img = World.Img("a", 5, tags: "app:1");
        var plan = Plan(World.Input([World.Ctr("old", img, stoppedDays: 10), World.Ctr("recent", img, stoppedDays: 2)], [img]));
        var ctrs = plan.Items.Where(i => i.Kind == CleanupKind.Container).ToList();
        Assert.Single(ctrs);
        Assert.StartsWith("old", ctrs[0].Display);
        Assert.Equal(["container", "rm", ctrs[0].Key], ctrs[0].Args);
    }

    [Fact]
    public void Container_of_running_compose_project_is_protected()
    {
        var img = World.Img("a", 100, tags: "zola-api:latest");
        var compose = new ComposeInfo([new ComposeProjectInfo("zola", true, [], false, [], true)]);
        var plan = Plan(World.Input([World.Ctr("zola-migrate-1", img, stoppedDays: 40, project: "zola")], [img], compose: compose));
        Assert.DoesNotContain(plan.Items, i => i.Kind == CleanupKind.Container);
        Assert.Contains(plan.Protected, p => p.Reason.Contains("compose project 'zola' is running"));
    }

    [Fact]
    public void Container_of_defined_but_stopped_compose_project_is_protected()
    {
        var img = World.Img("a", 100, tags: "zola-api:latest");
        var compose = new ComposeInfo([new ComposeProjectInfo("zola", false, [@"C:\src\compose.yaml"], true, [], true)]);
        var plan = Plan(World.Input([World.Ctr("zola-api-1", img, stoppedDays: 40, project: "zola")], [img], compose: compose));
        Assert.Contains(plan.Protected, p => p.Reason.Contains("defined on disk"));
        Assert.DoesNotContain(plan.Items, i => i.Kind == CleanupKind.Container);
    }

    [Fact]
    public void Container_of_compose_project_whose_files_are_gone_can_be_removed()
    {
        var img = World.Img("a", 100, tags: "gone-api:latest");
        var compose = new ComposeInfo([new ComposeProjectInfo("gone", false, [@"C:\deleted\compose.yaml"], false, [], false)]);
        var plan = Plan(World.Input([World.Ctr("gone-api-1", img, stoppedDays: 40, project: "gone")], [img], compose: compose));
        Assert.Contains(plan.Items, i => i.Kind == CleanupKind.Container);
    }

    [Fact]
    public void Container_whose_image_is_allow_listed_is_protected()
    {
        var img = World.Img("a", 100, tags: "postgres:16");
        var plan = Plan(World.Input([World.Ctr("pg-scratch", img, stoppedDays: 40)], [img]), null, "postgres:*");
        Assert.Contains(plan.Protected, p => p.Kind == CleanupKind.Container && p.Reason.Contains("postgres:*"));
        Assert.DoesNotContain(plan.Items, i => i.Kind != CleanupKind.BuildCache);
    }

    [Fact]
    public void Containers_option_off_selects_none()
    {
        var img = World.Img("a", 1, tags: "x:1");
        var o = World.AllOn();
        o.RemoveStoppedContainers = false;
        Assert.DoesNotContain(Plan(World.Input([World.Ctr("old", img, stoppedDays: 300)], [img]), o).Items,
            i => i.Kind == CleanupKind.Container);
    }

    // ---- images ----------------------------------------------------------------------------

    [Fact]
    public void Dangling_unused_image_removed_by_id()
    {
        var d = World.Img("d", 1);
        var plan = Plan(World.Input([], [d], dangling: [d]));
        var item = Assert.Single(plan.Items, i => i.Kind == CleanupKind.Image);
        Assert.Equal(["image", "rm", d.Id], item.Args);
        Assert.Contains("dangling", item.Reason);
    }

    [Fact]
    public void Untagged_intermediate_layer_that_is_not_dangling_is_ignored()
    {
        var layer = World.Img("l", 400); // <none> but not in the dangling set
        Assert.DoesNotContain(Plan(World.Input([], [layer])).Items, i => i.Kind == CleanupKind.Image);
    }

    [Fact]
    public void Old_unused_tagged_image_removed_by_all_tags()
    {
        var img = World.Img("a", 60, tags: ["zola/api:build-1", "zola/api:build-1-alias"]);
        var item = Assert.Single(Plan(World.Input([], [img])).Items, i => i.Kind == CleanupKind.Image);
        Assert.Equal(["image", "rm", "zola/api:build-1", "zola/api:build-1-alias"], item.Args);
    }

    [Fact]
    public void Young_unused_image_is_kept()
    {
        var img = World.Img("a", 10, tags: "zola/api:new");
        Assert.DoesNotContain(Plan(World.Input([], [img])).Items, i => i.Kind == CleanupKind.Image);
    }

    [Fact]
    public void Image_used_by_running_container_is_protected_even_if_old()
    {
        var img = World.Img("a", 400, tags: "postgres:16");
        var plan = Plan(World.Input([World.Ctr("db", img, running: true)], [img]));
        Assert.DoesNotContain(plan.Items, i => i.Kind == CleanupKind.Image);
    }

    [Fact]
    public void Image_used_by_a_kept_stopped_container_is_protected()
    {
        var img = World.Img("a", 400, tags: "tool:1");
        var plan = Plan(World.Input([World.Ctr("recently-stopped", img, stoppedDays: 1)], [img]));
        Assert.Contains(plan.Protected, p => p.Kind == CleanupKind.Image && p.Reason.Contains("stopped container recently-stopped"));
    }

    [Fact]
    public void Image_becomes_eligible_when_its_only_container_is_removed_in_the_same_plan()
    {
        var img = World.Img("a", 400, tags: "tool:1");
        var plan = Plan(World.Input([World.Ctr("ancient", img, stoppedDays: 90)], [img]));
        Assert.Contains(plan.Items, i => i.Kind == CleanupKind.Container);
        Assert.Contains(plan.Items, i => i.Kind == CleanupKind.Image);
        // containers run before images
        Assert.True(plan.Items.ToList().FindIndex(i => i.Kind == CleanupKind.Container)
                    < plan.Items.ToList().FindIndex(i => i.Kind == CleanupKind.Image));
    }

    [Fact]
    public void Image_defined_by_active_compose_project_is_protected_without_containers()
    {
        var img = World.Img("a", 400, tags: "postgres:16");
        var compose = new ComposeInfo([new ComposeProjectInfo("zola", false, ["f"], true, ["docker.io/library/postgres:16"], true)]);
        var plan = Plan(World.Input([], [img], compose: compose));
        Assert.Contains(plan.Protected, p => p.Reason.Contains("compose project 'zola'"));
    }

    [Fact]
    public void Compose_image_without_tag_matches_latest()
    {
        var img = World.Img("a", 400, tags: "zola-api:latest");
        var compose = new ComposeInfo([new ComposeProjectInfo("zola", false, ["f"], true, ["zola-api"], true)]);
        Assert.Contains(Plan(World.Input([], [img], compose: compose)).Protected, p => p.Reason.Contains("zola"));
    }

    [Fact]
    public void When_compose_config_fails_project_prefixed_images_are_protected()
    {
        var img = World.Img("a", 400, tags: "zola-frontend:latest");
        var other = World.Img("b", 400, tags: "unrelated:1");
        var compose = new ComposeInfo([new ComposeProjectInfo("zola", true, ["f"], true, [], ImagesKnown: false)]);
        var plan = Plan(World.Input([], [img, other], compose: compose));
        Assert.Contains(plan.Protected, p => p.Display == "zola-frontend:latest");
        Assert.Contains(plan.Items, i => i.Display == "unrelated:1");
    }

    [Fact]
    public void Inactive_compose_project_does_not_protect_images()
    {
        var img = World.Img("a", 400, tags: "old-api:latest");
        var compose = new ComposeInfo([new ComposeProjectInfo("old", false, ["gone.yaml"], false, ["old-api"], true)]);
        Assert.Contains(Plan(World.Input([], [img], compose: compose)).Items, i => i.Display == "old-api:latest");
    }

    [Theory]
    [InlineData("postgres:*")]
    [InlineData("postgres")]
    [InlineData("POSTGRES:16")]
    [InlineData("*gres*")]
    public void Allow_list_globs_protect_images(string pattern)
    {
        var img = World.Img("a", 400, tags: "postgres:16");
        var plan = Plan(World.Input([], [img]), null, pattern);
        Assert.Contains(plan.Protected, p => p.Reason.Contains(pattern));
        Assert.DoesNotContain(plan.Items, i => i.Kind == CleanupKind.Image);
    }

    [Fact]
    public void Allow_list_on_one_tag_protects_the_whole_image()
    {
        var img = World.Img("a", 400, tags: ["registry/x/keep:1", "registry/x/other:1"]);
        Assert.DoesNotContain(Plan(World.Input([], [img]), null, "registry/x/keep:*").Items, i => i.Kind == CleanupKind.Image);
    }

    // ---- build cache -----------------------------------------------------------------------

    [Fact]
    public void Build_cache_over_cap_is_trimmed_with_detected_flag()
    {
        var cache = new DiskUsageRow("Build Cache", 611, 0, 24_900_000_000, 22_750_000_000);
        var item = Assert.Single(Plan(World.Input([], [], cache: cache)).Items);
        Assert.Equal(["builder", "prune", "-f", "--max-used-space", "10000000000"], item.Args);
        Assert.Equal(14_900_000_000, item.EstimatedBytes); // size - cap, under reclaimable
    }

    [Fact]
    public void Build_cache_estimate_never_exceeds_reclaimable()
    {
        var cache = new DiskUsageRow("Build Cache", 77, 0, 10_300_000_000, 200_000_000);
        var o = World.AllOn();
        o.BuildCacheCapGb = 5;
        Assert.Equal(200_000_000, Assert.Single(Plan(World.Input([], [], cache: cache), o).Items).EstimatedBytes);
    }

    [Fact]
    public void Build_cache_under_cap_is_left_alone()
    {
        var cache = new DiskUsageRow("Build Cache", 1, 0, 2_000_000_000, 2_000_000_000);
        var plan = Plan(World.Input([], [], cache: cache));
        Assert.Empty(plan.Items);
        Assert.Contains(plan.Protected, p => p.Kind == CleanupKind.BuildCache && p.Reason.Contains("under"));
    }

    [Fact]
    public void Old_keep_storage_flag_is_used_when_that_is_what_docker_has()
    {
        var cache = new DiskUsageRow("Build Cache", 1, 0, 20_000_000_000, 20_000_000_000);
        Assert.Contains("--keep-storage", Assert.Single(Plan(World.Input([], [], cache: cache, flag: "--keep-storage")).Items).Args);
    }

    // ---- global safety ---------------------------------------------------------------------

    [Fact]
    public void Every_planned_command_passes_the_guard_and_none_touches_volumes()
    {
        var imgs = Enumerable.Range(0, 20).Select(i => World.Img($"e{i:00}", i * 10, tags: $"app:{i}")).ToList();
        var dang = Enumerable.Range(0, 5).Select(i => World.Img($"d{i:00}", 1)).ToList();
        var ctrs = imgs.Take(10).Select((im, i) => World.Ctr("c" + i, im, running: i % 3 == 0, stoppedDays: i * 5, volumes: "vol" + i)).ToList();
        var plan = Plan(World.Input(ctrs, imgs.Concat(dang), dang, cache: new DiskUsageRow("Build Cache", 1, 0, 50_000_000_000, 40_000_000_000)));

        Assert.NotEmpty(plan.Items);
        Assert.All(plan.Items, i =>
        {
            Assert.True(CommandGuard.IsAllowed(i.Args, out var why), why);
            Assert.NotEqual("volume", i.Args[0]);
            Assert.DoesNotContain("-f", i.Args.Where(a => i.Kind != CleanupKind.BuildCache));
        });
        Assert.DoesNotContain(plan.Items, i => ctrs.Any(c => c.IsRunning && c.Id == i.Key));
    }

    [Fact]
    public void There_is_no_volume_cleanup_kind() =>
        Assert.DoesNotContain("Volume", Enum.GetNames<CleanupKind>());
}

public class CommandGuardTests
{
    [Theory]
    [InlineData("container rm abc123")]
    [InlineData("image rm sha256:abc")]
    [InlineData("image rm repo/a:1 repo/a:2")]
    [InlineData("builder prune -f --max-used-space 10000000000")]
    [InlineData("builder prune -f --keep-storage 10000000000")]
    [InlineData("volume rm pgdata")]
    public void Allows_only_the_known_commands(string cmd) =>
        Assert.True(CommandGuard.IsAllowed(cmd.Split(' '), out _));

    [Theory]
    [InlineData("container rm -f abc")]
    [InlineData("container rm --force abc")]
    [InlineData("container rm -v abc")]
    [InlineData("image rm -f sha256:abc")]
    [InlineData("image rm")]
    [InlineData("system prune -a")]
    [InlineData("system prune --volumes")]
    [InlineData("volume prune")]
    [InlineData("volume rm -f pgdata")]
    [InlineData("builder prune -a -f")]
    [InlineData("builder prune -f --max-used-space 0")]
    [InlineData("container stop abc")]
    [InlineData("rm abc")]
    public void Blocks_everything_else(string cmd) =>
        Assert.False(CommandGuard.IsAllowed(cmd.Split(' '), out _));
}

public sealed class CleanupExecutorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dockwarden-exec-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Executes_reviewed_items_and_skips_ones_that_changed()
    {
        var a = World.Img("a", 100, tags: "old:1");
        var b = World.Img("b", 100, tags: "other:1");
        var reviewedInput = World.Input([], [a, b]);
        var plan = CleanupPlanner.Plan(reviewedInput, World.AllOn(), []);
        Assert.Equal(2, plan.Items.Count);

        // Between preview and execute, a container started using image b.
        var fresh = World.Input([World.Ctr("new", b, running: true)], [a, b]);

        var fake = new FakeRunner()
            .On("system df", CommandResult.Ok(Fixtures.SystemDf))
            .On("image rm", CommandResult.Ok("Untagged: old:1"));
        var log = new AppLog(_dir);
        var exec = new CleanupExecutor(new DockerCli(fake, "docker", () => true), log);

        var run = await exec.ExecuteAsync(plan, _ => Task.FromResult(fresh), []);

        Assert.Equal(1, run.Removed);
        Assert.Equal(1, run.Skipped);
        Assert.Contains(run.Outcomes, o => o.Status == OutcomeStatus.Skipped && o.Message.Contains("running container new"));
        Assert.Single(fake.Calls, c => c.StartsWith("image rm"));
        Assert.DoesNotContain(fake.Calls, c => c.Contains("other:1"));
        var cleanupLog = File.ReadAllText(Directory.GetFiles(_dir, "cleanup-*.log").Single());
        Assert.Contains("REMOVED Image old:1", cleanupLog);
        Assert.Contains("SKIPPED Image other:1", cleanupLog);
    }

    [Fact]
    public async Task Item_newly_allow_listed_is_skipped()
    {
        var a = World.Img("a", 100, tags: "precious:1");
        var plan = CleanupPlanner.Plan(World.Input([], [a]), World.AllOn(), []);
        var fake = new FakeRunner().On("system df", CommandResult.Ok(Fixtures.SystemDf));
        var exec = new CleanupExecutor(new DockerCli(fake, "docker", () => true), new AppLog(_dir));

        var run = await exec.ExecuteAsync(plan, _ => Task.FromResult(World.Input([], [a])), ["precious:*"]);

        Assert.Equal(1, run.Skipped);
        Assert.DoesNotContain(fake.Calls, c => c.StartsWith("image rm"));
    }

    [Fact]
    public async Task Failure_is_recorded_not_thrown()
    {
        var a = World.Img("a", 100, tags: "x:1");
        var plan = CleanupPlanner.Plan(World.Input([], [a]), World.AllOn(), []);
        var fake = new FakeRunner()
            .On("system df", CommandResult.Ok(Fixtures.SystemDf))
            .On("image rm", CommandResult.Fail(1, "Error response from daemon: conflict: unable to remove repository reference"));
        var exec = new CleanupExecutor(new DockerCli(fake, "docker", () => true), new AppLog(_dir));

        var run = await exec.ExecuteAsync(plan, _ => Task.FromResult(World.Input([], [a])), []);
        Assert.Equal(1, run.Failed);
        Assert.Contains("conflict", run.Outcomes[0].Message);
    }

    [Fact]
    public async Task Dry_run_logs_but_runs_nothing()
    {
        var a = World.Img("a", 100, tags: "x:1");
        var plan = CleanupPlanner.Plan(World.Input([], [a]), World.AllOn(), []);
        var log = new AppLog(_dir);
        CleanupExecutor.LogDryRun(log, plan);
        var text = await File.ReadAllTextAsync(Directory.GetFiles(_dir, "cleanup-*.log").Single());
        Assert.Contains("DRY RUN would run: docker image rm x:1", text);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }
}

public class VolumeReviewTests
{
    private static VolumeInfo Vol(string name, int links = 0, bool anon = false, string? project = null, long size = 1_000_000)
    {
        var labels = new Dictionary<string, string>();
        if (anon) labels["com.docker.volume.anonymous"] = "";
        if (project is not null) labels[ContainerInfo.ComposeProjectLabel] = project;
        return new VolumeInfo(name, "local", labels, links, size);
    }

    [Fact]
    public void Mounted_volumes_cannot_be_removed_even_by_stopped_containers()
    {
        var img = World.Img("a", 1, tags: "postgres:16");
        var rows = VolumeReview.Review([Vol("pgdata")], [World.Ctr("db", img, stoppedDays: 300, volumes: "pgdata")], [], ComposeInfo.Empty);
        Assert.Equal(VolumeVerdict.InUse, rows[0].Verdict);
    }

    [Fact]
    public void Links_from_docker_also_mean_in_use() =>
        Assert.Equal(VolumeVerdict.InUse, VolumeReview.Review([Vol("x", links: 1)], [], [], ComposeInfo.Empty)[0].Verdict);

    [Fact]
    public void Allow_listed_volume_is_protected() =>
        Assert.Equal(VolumeVerdict.Protected, VolumeReview.Review([Vol("zola_pgdata")], [], ["*pgdata"], ComposeInfo.Empty)[0].Verdict);

    [Fact]
    public void Named_and_compose_volumes_are_removable_but_flagged()
    {
        var compose = new ComposeInfo([new ComposeProjectInfo("zola", false, ["f"], true, [], true)]);
        var rows = VolumeReview.Review([Vol("zola_db", project: "zola"), Vol("scratch"), Vol("abc", anon: true)], [], [], compose);
        Assert.All(rows, r => Assert.Equal(VolumeVerdict.Removable, r.Verdict));
        Assert.True(rows.Single(r => r.Volume.Name == "zola_db").Warn);
        Assert.True(rows.Single(r => r.Volume.Name == "scratch").Warn);
        Assert.False(rows.Single(r => r.Volume.Name == "abc").Warn);
    }

    [Fact]
    public async Task Remover_rechecks_and_skips_a_volume_that_got_mounted()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dockwarden-vol-" + Guid.NewGuid().ToString("N"));
        var fake = new FakeRunner()
            .On("ps -a -q --no-trunc --filter volume=busy", CommandResult.Ok("abc123\n"))
            .On("ps -a -q --no-trunc --filter volume=free", CommandResult.Ok(""))
            .On("volume rm free", CommandResult.Ok("free"));
        var remover = new VolumeRemover(new DockerCli(fake, "docker", () => true), new AppLog(dir));

        var outcomes = await remover.RemoveAsync([Vol("busy"), Vol("free")], []);

        Assert.Equal(OutcomeStatus.Skipped, outcomes[0].Status);
        Assert.Equal(OutcomeStatus.Removed, outcomes[1].Status);
        Assert.DoesNotContain("volume rm busy", fake.Calls);
        Assert.DoesNotContain(fake.Calls, c => c.Split(' ').Contains("-f") || c.Contains("--force"));
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }
}

public class VolumeParsingTests
{
    [Fact]
    public void Parses_df_verbose_volumes_and_label_commas()
    {
        const string json = """
            {"Images":[],"Containers":[],"BuildCache":[],"Volumes":[
              {"Driver":"local","Labels":"com.docker.volume.anonymous=","Links":"1","Name":"dfc3","Size":"10.64MB"},
              {"Driver":"local","Labels":"com.docker.compose.project=zola,com.docker.compose.volume=pg,note=a,b","Links":"0","Name":"zola_pg","Size":"2.125GB"}
            ]}
            """;
        var v = DockerOutputParser.ParseVolumesFromDfVerbose(json);
        Assert.Equal(2, v.Count);
        Assert.True(v[0].IsAnonymous);
        Assert.Equal(1, v[0].Links);
        Assert.Equal("zola", v[1].ComposeProject);
        Assert.Equal("a,b", v[1].Labels["note"]);
        Assert.Equal(2_125_000_000, v[1].SizeBytes);
    }

    [Fact]
    public void Inspect_reads_volume_mounts_not_binds()
    {
        const string json = """
            [{"Id":"x","Name":"/db","Created":"2026-12-01T00:00:00Z","State":{"Status":"running","Running":true},
              "Image":"sha256:1","Config":{"Image":"postgres:16","Labels":{}},
              "Mounts":[{"Type":"bind","Source":"C:\\x"},{"Type":"volume","Name":"pgdata"}]}]
            """;
        Assert.Equal(["pgdata"], DockerOutputParser.ParseContainerInspect(json)[0].Volumes);
    }
}
