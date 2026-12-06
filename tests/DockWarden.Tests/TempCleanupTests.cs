using DockWarden.Core.Policy;
using DockWarden.Core.Settings;
using DockWarden.Core.Storage;

namespace DockWarden.Tests;

public sealed class TempCleanupTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "dw-tempclean-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private static readonly DateTime Now = DateTime.UtcNow;

    public TempCleanupTests()
    {
        _root = Path.Combine(_base, "Temp"); // stands in for %LOCALAPPDATA%\Temp
        Directory.CreateDirectory(_root);
    }

    private string Make(string rel, int ageDays, int size = 100, int? createdDaysAgo = null)
    {
        var p = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, new byte[size]);
        File.SetCreationTimeUtc(p, Now.AddDays(-(createdDaysAgo ?? ageDays)));
        File.SetLastWriteTimeUtc(p, Now.AddDays(-ageDays));
        return p;
    }

    private void AgeDir(string rel, int days)
    {
        var d = Path.Combine(_root, rel);
        Directory.SetCreationTimeUtc(d, Now.AddDays(-days));
        Directory.SetLastWriteTimeUtc(d, Now.AddDays(-days));
    }

    [Fact]
    public void Plan_takes_only_files_neither_created_nor_changed_recently()
    {
        var old = Make(@"a\old.tmp", 30, 500);
        Make("fresh.log", 1, 200);
        Make(@"setup\unpacked.dll", 400, 300, createdDaysAgo: 0); // old date but just extracted by an installer
        var plan = TempCleaner.Plan(_root, 7, Now);
        Assert.Equal(old, Assert.Single(plan.Files).Path);
        Assert.Equal(500, plan.Bytes);
        Assert.Equal(2, plan.RecentFiles);
        Assert.Equal(500, plan.RecentBytes);
    }

    [Fact]
    public void Execute_deletes_old_files_and_empty_old_folders_but_never_the_root()
    {
        Make(@"x\y\old1.tmp", 20);
        Make(@"x\old2.tmp", 20, 50);
        var keep = Make(@"keep\recent.tmp", 2);
        var ro = Make("readonly.tmp", 20);
        File.SetAttributes(ro, FileAttributes.ReadOnly);
        var plan = TempCleaner.Plan(_root, 7, Now);
        AgeDir(@"x\y", 20);
        AgeDir("x", 20);
        var logged = new List<string>();

        var r = TempCleaner.Execute(plan, 7, removeEmptyFolders: true, Now, logged.Add);

        Assert.Equal(3, r.Deleted);
        Assert.Equal(250, r.Bytes);
        Assert.False(Directory.Exists(Path.Combine(_root, "x")));
        Assert.True(File.Exists(keep));
        Assert.True(Directory.Exists(Path.Combine(_root, "keep")));
        Assert.True(Directory.Exists(_root));
        Assert.Equal(2, r.FoldersRemoved);
        Assert.Equal(5, logged.Count);
        Assert.All(logged, l => Assert.StartsWith("TEMP DELETED", l));
    }

    [Fact]
    public void Fresh_empty_folders_are_kept()
    {
        Make(@"new\old.tmp", 20);
        var plan = TempCleaner.Plan(_root, 7, Now);
        var r = TempCleaner.Execute(plan, 7, true, Now);
        Assert.Equal(1, r.Deleted);
        Assert.Equal(0, r.FoldersRemoved); // folder was created just now: an app may be about to use it
        Assert.True(Directory.Exists(Path.Combine(_root, "new")));
    }

    [Fact]
    public void Files_changed_after_planning_or_in_use_are_skipped()
    {
        var changed = Make("changed.tmp", 20);
        var busy = Make("busy.tmp", 20);
        var plan = TempCleaner.Plan(_root, 7, Now);
        File.SetLastWriteTimeUtc(changed, Now);
        TempRunResult r;
        using (new FileStream(busy, FileMode.Open, FileAccess.Read, FileShare.None))
            r = TempCleaner.Execute(plan, 7, false, Now);
        Assert.Equal(0, r.Deleted);
        Assert.Equal(1, r.Changed);
        Assert.Equal(1, r.InUse);
        Assert.True(File.Exists(changed));
        Assert.True(File.Exists(busy));
    }

    [Fact]
    public void Paths_outside_the_root_are_never_deleted()
    {
        var outside = Path.Combine(_base, "important.doc");
        File.WriteAllBytes(outside, new byte[10]);
        File.SetLastWriteTimeUtc(outside, Now.AddDays(-100));
        File.SetCreationTimeUtc(outside, Now.AddDays(-100));
        var forged = new TempPlan(_root, [new TempItem(outside, 10, Now.AddDays(-100))], 0, 0);
        var r = TempCleaner.Execute(forged, 7, false, Now);
        Assert.Equal(0, r.Deleted);
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public void Links_inside_temp_are_not_followed()
    {
        var target = Path.Combine(_base, "elsewhere");
        Directory.CreateDirectory(target);
        var precious = Path.Combine(target, "precious.db");
        File.WriteAllBytes(precious, new byte[10]);
        File.SetLastWriteTimeUtc(precious, Now.AddDays(-100));
        File.SetCreationTimeUtc(precious, Now.AddDays(-100));
        try { Directory.CreateSymbolicLink(Path.Combine(_root, "link"), target); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; } // symlinks need developer mode; nothing to test then
        var plan = TempCleaner.Plan(_root, 7, Now);
        Assert.Empty(plan.Files);
        TempCleaner.Execute(plan, 7, true, Now);
        Assert.True(File.Exists(precious));
    }

    [Fact]
    public void Only_Temp_directly_under_LocalAppData_or_Windows_is_a_root()
    {
        var local = _base;
        var win = Path.Combine(_base, "Windows");
        Directory.CreateDirectory(Path.Combine(win, "Temp"));
        Directory.CreateDirectory(Path.Combine(_base, "Docs", "Temp"));
        Assert.True(TempCleaner.IsSafeRoot(_root, local, win));
        Assert.True(TempCleaner.IsSafeRoot(_root + "\\", local, win));
        Assert.True(TempCleaner.IsSafeRoot(Path.Combine(win, "Temp"), local, win));
        Assert.False(TempCleaner.IsSafeRoot(Path.Combine(_base, "Docs", "Temp"), local, win));
        Assert.False(TempCleaner.IsSafeRoot(_base, local, win));
        Assert.False(TempCleaner.IsSafeRoot(@"C:\", local, win));
        Assert.False(TempCleaner.IsSafeRoot(Path.Combine(_base, "Missing", "Temp"), local, win));

        Assert.Equal([_root], TempCleaner.Roots(elevated: false, _root, local, win));
        Assert.Equal([_root, Path.Combine(win, "Temp")], TempCleaner.Roots(elevated: true, _root, local, win));
        Assert.Empty(TempCleaner.Roots(false, Path.Combine(_base, "Docs", "Temp"), local, win));
    }

    [Fact]
    public async Task Runner_logs_start_files_and_summary()
    {
        Make("old.tmp", 30, 1234);
        var logDir = Path.Combine(_base, "logs");
        var log = new DockWarden.Core.Logging.AppLog(logDir);
        var r = await new TempCleanupRunner(log).RunAsync(new TempCleanupSettings { MinAgeDays = 7 }, [_root], "SCHEDULE");
        Assert.Equal(1, r.Deleted);
        var text = File.ReadAllText(Directory.GetFiles(logDir, "cleanup-*.log").Single());
        Assert.Contains("TEMP CLEANUP (SCHEDULE) start", text);
        Assert.Contains("TEMP DELETED", text);
        Assert.Contains("old.tmp", text);
        Assert.Contains("1 temp files removed", text);
    }

    [Fact]
    public void Settings_default_off_validate_and_schedule()
    {
        var s = new TempCleanupSettings();
        Assert.False(s.Enabled);
        Assert.Equal("03:30", s.DailyTime);
        Assert.Equal(7, s.MinAgeDays);
        Assert.Empty(s.Validate());
        Assert.NotEmpty(new TempCleanupSettings { MinAgeDays = 0 }.Validate());
        Assert.NotEmpty(new TempCleanupSettings { DailyTime = "nope" }.Validate());

        var on = new TempCleanupSettings { Enabled = true, EnabledAt = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero) };
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 3, 30, 0, TimeSpan.Zero), PolicySchedule.NextRun(on, on.EnabledAt.Value, TimeZoneInfo.Utc));
    }

    [Fact]
    public void Both_schedules_survive_a_settings_round_trip()
    {
        var a = new AppSettings();
        a.Policy.Enabled = true;
        a.Policy.LastRun = new DateTimeOffset(2026, 12, 1, 3, 0, 0, TimeSpan.Zero);
        a.TempCleanup.Enabled = true;
        a.TempCleanup.MinAgeDays = 14;
        a.TempCleanup.LastResult = "ok";
        var b = a.Clone();
        Assert.True(b.Policy.Enabled);
        Assert.Equal(a.Policy.LastRun, b.Policy.LastRun);
        Assert.True(b.TempCleanup.Enabled);
        Assert.Equal(14, b.TempCleanup.MinAgeDays);
        Assert.Equal("ok", b.TempCleanup.LastResult);
    }

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_base, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_base, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
