using DockWarden.Core.Memory;

namespace DockWarden.Tests;

public class MemoryTests
{
    private const long MB = 1024 * 1024;

    [Fact]
    public void Processes_with_the_same_name_become_one_row_largest_first()
    {
        var rows = MemoryGrouping.Group(
        [
            new(10, "chrome", 300 * MB, 200 * MB, 1),
            new(11, "Chrome", 200 * MB, 100 * MB, 1),
            new(20, "Code", 400 * MB, 350 * MB, 1),
            new(30, "notepad", 10 * MB, 5 * MB, 1),
        ], selfPid: 999);

        Assert.Equal(["chrome", "Code", "notepad"], rows.Select(r => r.Name));
        var chrome = rows[0];
        Assert.Equal(2, chrome.Count);
        Assert.Equal(500 * MB, chrome.WorkingSet);
        Assert.Equal(300 * MB, chrome.Private);
        Assert.Equal([10, 11], chrome.Pids);
        Assert.True(chrome.CanClose);
    }

    [Theory]
    [InlineData(4, "System", 0, AppKind.Protected)]
    [InlineData(700, "lsass", 0, AppKind.Protected)]
    [InlineData(800, "explorer", 1, AppKind.Protected)]
    [InlineData(801, "csrss", 1, AppKind.Protected)]
    [InlineData(900, "SomeService", 0, AppKind.Protected)]   // services run in session 0
    [InlineData(1000, "VmmemWSL", 0, AppKind.WslVm)]
    [InlineData(1001, "Memory Compression", 0, AppKind.Compression)]
    [InlineData(1002, "chrome", 1, AppKind.Normal)]
    [InlineData(42, "DockWarden", 1, AppKind.Self)]
    [InlineData(43, "DockWarden", 1, AppKind.Self)] // another copy (e.g. the installed tray app) is not offered for closing either
    public void Kinds(int pid, string name, int session, AppKind expected) =>
        Assert.Equal(expected, MemoryGrouping.KindOf(new ProcessMem(pid, name, 1, 1, session), selfPid: 42));

    [Fact]
    public void Only_ordinary_apps_can_be_closed_and_windows_internals_are_not_trimmed()
    {
        var rows = MemoryGrouping.Group(
        [
            new(1, "svchost", 50 * MB, 1, 0),
            new(2, "VmmemWSL", 4000 * MB, 1, 0),
            new(3, "Memory Compression", 600 * MB, 1, 0),
            new(40, "chrome", 10 * MB, 1, 1), // (pid 4 is always System)
            new(5, "DockWarden", 10 * MB, 1, 1),
        ], selfPid: 5);
        var byName = rows.ToDictionary(r => r.Name);
        Assert.False(byName["svchost"].CanClose);
        Assert.False(byName["svchost"].CanTrim);
        Assert.True(byName["VmmemWSL"].CanTrim);
        Assert.False(byName["VmmemWSL"].CanClose);
        Assert.False(byName["Memory Compression"].CanTrim);
        Assert.False(byName["DockWarden"].CanClose);
        Assert.True(byName["chrome"].CanClose);
        Assert.Contains("WSL", byName["VmmemWSL"].Note);
    }

    [Fact]
    public void A_protected_copy_never_merges_with_a_closable_one()
    {
        var rows = MemoryGrouping.Group([new(1, "helper", 10, 1, 0), new(2, "helper", 10, 1, 1)], selfPid: 99);
        Assert.Equal(2, rows.Count);
        Assert.Single(rows, r => r.CanClose);
    }

    [Fact]
    public void System_totals()
    {
        var s = new SystemMem(Total: 32_000, Available: 8_000, Cached: 6_000, CommitTotal: 30_000, CommitLimit: 40_000, Compressed: 500);
        Assert.Equal(24_000, s.InUse);
        Assert.Equal(75, s.InUsePercent);
    }

    [Fact]
    public void Wsl_cache_drop_prefers_docker_desktop()
    {
        Assert.Equal("docker-desktop", MemoryGrouping.DistroForCacheDrop(["Ubuntu", "docker-desktop"]));
        Assert.Equal("Ubuntu", MemoryGrouping.DistroForCacheDrop(["Ubuntu"]));
        Assert.Null(MemoryGrouping.DistroForCacheDrop([]));
    }
}
