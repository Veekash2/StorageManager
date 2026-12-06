using DockWarden.Core.Storage;

namespace DockWarden.Tests;

/// <summary>In-memory file system: "C:\a\b" => entries. Paths in <see cref="Denied"/> throw access denied.</summary>
internal sealed class FakeFs : IDirectoryReader
{
    public Dictionary<string, List<RawEntry>> Dirs { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Denied { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> ReadCalls { get; } = [];
    private static readonly long T = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

    public FakeFs File(string path, long size, uint attrs = 0)
    {
        var (dir, name) = Split(path);
        Ensure(dir).Add(new RawEntry(name, false, size, T, attrs));
        return this;
    }

    public FakeFs Dir(string path, uint attrs = 0, uint tag = 0)
    {
        if (path.Length <= 3) { Dirs.TryAdd(path, []); return this; } // drive root
        var (parent, name) = Split(path);
        if (parent is not null && !Ensure(parent).Any(e => e.Name == name)) Ensure(parent).Add(new RawEntry(name, true, 0, T, attrs | FileAttr.Directory, tag));
        if (!Dirs.ContainsKey(path)) Dirs[path] = [];
        return this;
    }

    private List<RawEntry> Ensure(string dir)
    {
        if (Dirs.TryGetValue(dir, out var l)) return l;
        Dir(dir);
        return Dirs[dir];
    }

    private static (string Parent, string Name) Split(string path)
    {
        var i = path.LastIndexOf('\\');
        var parent = path[..i];
        if (parent.EndsWith(':')) parent += "\\";
        return (parent, path[(i + 1)..]);
    }

    public IReadOnlyList<RawEntry> Read(string path)
    {
        lock (ReadCalls) ReadCalls.Add(path);
        if (Denied.Contains(path)) throw new UnauthorizedAccessException("Access denied");
        return Dirs.TryGetValue(path, out var l) ? l.ToList() : throw new DirectoryNotFoundException(path);
    }
}

public class StorageScannerTests
{
    private const long MB = 1_000_000;

    private static FakeFs World() => new FakeFs()
        .Dir(@"C:\")
        .File(@"C:\pagefile.sys", 8000 * MB)
        .File(@"C:\Users\me\Videos\holiday.mp4", 3000 * MB)
        .File(@"C:\Users\me\Videos\clip.MP4", 500 * MB)
        .File(@"C:\Users\me\Documents\cv.pdf", 2 * MB)
        .File(@"C:\Users\me\proj\node_modules\react\index.js", 120 * MB)
        .File(@"C:\Users\me\proj\node_modules\x\node_modules\y\big.js", 60 * MB)
        .File(@"C:\Users\me\proj\src\app.ts", 1 * MB)
        .File(@"C:\Users\me\OneDrive\cloud.zip", 900 * MB, FileAttr.RecallOnDataAccess)
        .File(@"C:\Users\me\AppData\Local\Docker\wsl\disk\docker_data.vhdx", 129_000 * MB)
        .File(@"C:\Windows\WinSxS\comp.dll", 200 * MB)
        .File(@"C:\Windows\System32\noread\secret.bin", 5 * MB)
        .File(@"C:\Real\target.dat", 700 * MB)
        .Dir(@"C:\Users\me\Link", FileAttr.ReparsePoint, 0xA0000003); // junction

    private static ScanResult Scan(FakeFs fs, string root = @"C:\", int parallelism = 4) =>
        new StorageScanner(fs).Scan(root, parallelism: parallelism);

    [Fact]
    public void Totals_roll_up_and_children_are_sorted_largest_first()
    {
        var fs = World();
        fs.Denied.Add(@"C:\Windows\System32\noread");
        var r = Scan(fs);
        var root = r.Root;

        var expected = (8000 + 3000 + 500 + 2 + 120 + 60 + 1 + 129_000 + 200 + 700) * MB; // cloud-only and unreadable excluded
        Assert.Equal(expected, root.Size);
        Assert.Equal("Users", root.Children[0].Name);
        Assert.True(root.Children.Zip(root.Children.Skip(1)).All(p => p.First.Size >= p.Second.Size));
        Assert.Equal(1, r.Errors);
        Assert.True((StorageTree.Find(root, @"C:\Windows\System32\noread")!.Flags & DirFlags.Denied) != 0);
        Assert.Equal(1, r.CloudOnlyFiles);
        Assert.Equal(900 * MB, r.CloudOnlyBytes);
        Assert.Equal(11, root.FileCount); // cloud placeholder is listed (as 0 bytes), unreadable file isn't
    }

    [Fact]
    public void Links_are_listed_but_never_followed()
    {
        var fs = World();
        fs.File(@"C:\Users\me\Link\shouldnt-read.bin", 999 * MB);
        var r = Scan(fs);
        var link = StorageTree.Find(r.Root, @"C:\Users\me\Link")!;
        Assert.True(link.IsLink);
        Assert.Equal(0, link.Size);
        Assert.DoesNotContain(fs.ReadCalls, c => c.Contains(@"\Link"));
    }

    [Fact]
    public void Cloud_tags_are_followed()
    {
        // OneDrive folders are reparse points too, but not name surrogates.
        var fs = new FakeFs().Dir(@"C:\").Dir(@"C:\OneDrive", FileAttr.ReparsePoint, 0x9000001A).File(@"C:\OneDrive\local.docx", 5 * MB);
        Assert.Equal(5 * MB, Scan(fs).Root.Size);
    }

    [Fact]
    public void Largest_files_and_extension_totals()
    {
        var r = Scan(World());
        Assert.Equal("docker_data.vhdx", r.TopFiles[0].File.Name);
        Assert.Equal(@"C:\Users\me\AppData\Local\Docker\wsl\disk\docker_data.vhdx", r.TopFiles[0].FullPath);
        Assert.True(r.TopFiles.Zip(r.TopFiles.Skip(1)).All(p => p.First.File.Size >= p.Second.File.Size));
        var mp4 = r.Extensions.Single(e => e.Extension == ".mp4"); // .MP4 merged case-insensitively
        Assert.Equal(2, mp4.Files);
        Assert.Equal(3500 * MB, mp4.Bytes);
        Assert.Equal(FileCategories.Video, mp4.Category);
    }

    [Fact]
    public void Top_files_capped_at_1000_and_keep_the_biggest()
    {
        var fs = new FakeFs().Dir(@"C:\");
        for (var i = 1; i <= 1500; i++) fs.File($@"C:\d{i % 7}\f{i}.bin", i);
        var r = Scan(fs);
        Assert.Equal(StorageScanner.TopFileCount, r.TopFiles.Count);
        Assert.Equal(1500, r.TopFiles[0].File.Size);
        Assert.Equal(501, r.TopFiles[^1].File.Size);
        Assert.Equal(1500, r.Root.FileCount);
    }

    [Fact]
    public void Parallel_and_single_threaded_agree()
    {
        var fs = new FakeFs().Dir(@"C:\");
        var rnd = new Random(7);
        for (var i = 0; i < 3000; i++) fs.File($@"C:\a{i % 13}\b{i % 29}\c{i % 5}\f{i}.dat", rnd.Next(1, 1_000_000));
        var one = Scan(fs, parallelism: 1);
        var many = Scan(fs, parallelism: 8);
        Assert.Equal(one.Root.Size, many.Root.Size);
        Assert.Equal(one.Root.FileCount, many.Root.FileCount);
        Assert.Equal(one.Root.DirCount, many.Root.DirCount);
        Assert.Equal(3000, many.Root.FileCount);
    }

    [Fact]
    public void Scanning_a_folder_uses_its_path_as_root()
    {
        var r = Scan(World(), @"C:\Users\me\Videos");
        Assert.Equal(@"C:\Users\me\Videos", r.Root.FullPath);
        Assert.Equal(3500 * MB, r.Root.Size);
        Assert.Equal(@"C:\Users\me\Videos\holiday.mp4", r.TopFiles[0].FullPath);
    }

    [Fact]
    public void Cancelled_scan_returns_partial_result()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var r = new StorageScanner(World()).Scan(@"C:\", ct: cts.Token);
        Assert.True(r.Cancelled);
    }

    [Fact]
    public void Remove_updates_every_ancestor_and_search_finds_by_name()
    {
        var r = Scan(World());
        var root = r.Root;
        var before = root.Size;
        var nm = StorageTree.Find(root, @"C:\Users\me\proj\node_modules")!;
        var users = StorageTree.Find(root, @"C:\Users")!;
        var usersBefore = users.Size;
        StorageTree.RemoveDir(nm);
        Assert.Equal(before - 180 * MB, root.Size);
        Assert.Equal(usersBefore - 180 * MB, users.Size);
        Assert.Null(StorageTree.Find(root, @"C:\Users\me\proj\node_modules"));
        Assert.False(StorageTree.IsAttached(nm, root));

        var vids = StorageTree.Find(root, @"C:\Users\me\Videos")!;
        StorageTree.RemoveFile(vids, vids.Files[0]);
        Assert.Equal(500 * MB, vids.Size);
        Assert.Equal(1, vids.FileCount);

        var hits = StorageTree.Search(root, "CLIP");
        Assert.Equal("clip.MP4", Assert.Single(hits).Name);
        Assert.Contains(StorageTree.Search(root, "videos"), h => h.File is null && h.Dir.Name == "Videos");
    }
}

public class TreemapLayoutTests
{
    [Fact]
    public void Areas_are_proportional_and_fill_the_bounds()
    {
        long[] sizes = [600, 300, 60, 30, 9, 1];
        var bounds = new TreemapRect(10, 20, 400, 250);
        var rects = TreemapLayout.Squarify(sizes, bounds);
        var total = sizes.Sum();
        for (var i = 0; i < sizes.Length; i++)
        {
            Assert.Equal(bounds.Area * sizes[i] / total, rects[i].Area, 6);
            Assert.True(rects[i].X >= bounds.X - 1e-9 && rects[i].Y >= bounds.Y - 1e-9);
            Assert.True(rects[i].X + rects[i].W <= bounds.X + bounds.W + 1e-6);
            Assert.True(rects[i].Y + rects[i].H <= bounds.Y + bounds.H + 1e-6);
        }
        Assert.Equal(bounds.Area, rects.Sum(r => r.Area), 6);
    }

    [Fact]
    public void Rectangles_do_not_overlap()
    {
        var rnd = new Random(3);
        var sizes = Enumerable.Range(0, 60).Select(_ => (long)rnd.Next(1, 10_000)).OrderByDescending(x => x).ToArray();
        var r = TreemapLayout.Squarify(sizes, new TreemapRect(0, 0, 800, 300));
        for (var i = 0; i < r.Length; i++)
            for (var j = i + 1; j < r.Length; j++)
            {
                var ox = Math.Min(r[i].X + r[i].W, r[j].X + r[j].W) - Math.Max(r[i].X, r[j].X);
                var oy = Math.Min(r[i].Y + r[i].H, r[j].Y + r[j].H) - Math.Max(r[i].Y, r[j].Y);
                Assert.False(ox > 1e-6 && oy > 1e-6, $"{i} overlaps {j}");
            }
    }

    [Fact]
    public void Squarified_keeps_aspect_ratios_reasonable()
    {
        long[] sizes = [6, 6, 4, 3, 2, 2, 1];
        var r = TreemapLayout.Squarify(sizes, new TreemapRect(0, 0, 6, 4));
        Assert.All(r, x => Assert.True(Math.Max(x.W / x.H, x.H / x.W) < 4.5));
    }

    [Fact]
    public void Empty_and_zero_inputs()
    {
        Assert.Empty(TreemapLayout.Squarify([], new TreemapRect(0, 0, 10, 10)));
        var z = TreemapLayout.Squarify([5, 0], new TreemapRect(0, 0, 10, 10));
        Assert.Equal(100, z[0].Area, 6);
        Assert.Equal(0, z[1].Area);
        Assert.Equal(0, TreemapLayout.Squarify([0, 0], new TreemapRect(0, 0, 10, 10)).Sum(x => x.Area));
    }
}

public class HogDetectorTests
{
    private const long MB = 1_000_000;

    private static readonly HogContext Ctx = new(@"C:\Windows", @"C:\Users\me", @"C:\Users\me\AppData\Local", @"C:\Users\me\AppData\Local\Temp");

    [Fact]
    public void Finds_known_hogs_with_advice()
    {
        var fs = new FakeFs().Dir(@"C:\")
            .File(@"C:\hiberfil.sys", 13_000 * MB)
            .File(@"C:\Users\me\AppData\Local\Temp\setup.tmp", 400 * MB)
            .File(@"C:\Users\me\AppData\Local\npm-cache\_cacache\x", 900 * MB)
            .File(@"C:\Users\me\AppData\Local\Docker\wsl\disk\docker_data.vhdx", 129_000 * MB)
            .File(@"C:\Users\me\AppData\Local\Packages\Ubuntu\LocalState\ext4.vhdx", 20_000 * MB)
            .File(@"C:\Users\me\proj\node_modules\a\node_modules\b\x.js", 300 * MB)
            .File(@"C:\Users\me\AppData\Roaming\npm\node_modules\tool\x.js", 300 * MB)
            .File(@"C:\Users\me\small\node_modules\x.js", 1 * MB)
            .File(@"C:\Windows\WinSxS\x.dll", 5000 * MB);
        var scan = new StorageScanner(fs).Scan(@"C:\");
        var hogs = HogDetector.Find(scan, Ctx);

        Assert.Equal("docker_data.vhdx", Path.GetFileName(hogs[0].Path));
        Assert.Contains("Shrink disk", hogs[0].Advice);
        Assert.Contains(hogs, h => h.Path.EndsWith("ext4.vhdx") && h.Advice.Contains("WSL"));
        Assert.Contains(hogs, h => h.Path == @"C:\hiberfil.sys" && h.Advice.Contains("powercfg"));
        Assert.Contains(hogs, h => h.Category == "Temp files");
        Assert.Contains(hogs, h => h.Category == "Package cache" && h.Path.EndsWith("npm-cache"));
        Assert.Contains(hogs, h => h.Category == "Windows components" && h.Advice.Contains("Don't delete"));
        var nm = Assert.Single(hogs, h => h.Category == "node_modules"); // outermost only, small and global npm skipped
        Assert.Equal(@"C:\Users\me\proj\node_modules", nm.Path);
        Assert.True(hogs.Zip(hogs.Skip(1)).All(p => p.First.Bytes >= p.Second.Bytes));
    }

    [Fact]
    public void Folder_scan_skips_drive_root_rules()
    {
        var fs = new FakeFs().Dir(@"C:\").File(@"C:\hiberfil.sys", 13_000 * MB).File(@"C:\Users\me\a.bin", 1);
        var hogs = HogDetector.Find(new StorageScanner(fs).Scan(@"C:\Users"), Ctx);
        Assert.DoesNotContain(hogs, h => h.Category == "System file");
    }
}

public class DeleteGuardTests
{
    private static readonly DeleteGuardContext Ctx = new(
        @"C:\Windows", @"C:\Program Files", @"C:\Program Files (x86)", @"C:\ProgramData",
        @"C:\Users\me", @"C:\Users\me\AppData\Local", @"C:\Users\me\AppData\Roaming",
        @"C:\Users\me\AppData\Local\Docker", @"C:\Users\me\AppData\Local\DockWarden", @"C:\Tools\DockWarden\");

    [Theory]
    [InlineData(@"C:\", true)]
    [InlineData(@"D:\", true)]
    [InlineData(@"C:\Windows", true)]
    [InlineData(@"C:\Windows\Temp\x.tmp", false)]
    [InlineData(@"C:\windows\system32", true)]
    [InlineData(@"C:\Program Files\App", true)]
    [InlineData(@"C:\Program Files (x86)\App\a.exe", false)]
    [InlineData(@"C:\ProgramData\Thing", true)]
    [InlineData(@"C:\pagefile.sys", false)]
    [InlineData(@"C:\hiberfil.sys", false)]
    [InlineData(@"C:\$Recycle.Bin", true)]
    [InlineData(@"C:\System Volume Information", true)]
    [InlineData(@"C:\Users", true)]
    [InlineData(@"C:\Users\me", true)]
    [InlineData(@"C:\Users\other", true)]
    [InlineData(@"C:\Users\me\Documents", true)]
    [InlineData(@"C:\Users\me\Downloads", true)]
    [InlineData(@"C:\Users\me\AppData", true)]
    [InlineData(@"C:\Users\me\AppData\Local", true)]
    [InlineData(@"C:\Users\me\AppData\Local\Packages", true)]
    [InlineData(@"C:\Users\me\AppData\Local\Docker\wsl\disk\docker_data.vhdx", false)]
    [InlineData(@"C:\Users\me\AppData\Local\Docker\run.stale-1", true)]
    [InlineData(@"C:\Users\me\AppData\Local\DockWarden\logs", true)]
    [InlineData(@"C:\Tools\DockWarden\DockWarden.exe", false)]
    [InlineData(@"C:\VMs\kali.vhdx", false)]
    public void Refuses_system_profile_docker_and_virtual_disks(string path, bool isDir) =>
        Assert.NotNull(DeleteGuard.Check(path, isDir, Ctx));

    [Theory]
    [InlineData(@"C:\Users\me\Downloads\ISO\omarchy-4.0.1.iso", false)]
    [InlineData(@"C:\Users\me\Downloads\old-installers", true)]
    [InlineData(@"C:\Users\me\source\app\node_modules", true)]
    [InlineData(@"C:\Users\me\AppData\Local\Temp\junk", true)]
    [InlineData(@"C:\Users\me\AppData\Local\npm-cache", true)]
    [InlineData(@"C:\Riot Games\Old", true)]
    [InlineData(@"D:\Backups\2019.zip", false)]
    public void Allows_ordinary_files_and_folders(string path, bool isDir) =>
        Assert.Null(DeleteGuard.Check(path, isDir, Ctx));

    [Fact]
    public void Links_are_refused() =>
        Assert.Contains("link", DeleteGuard.Check(@"C:\Users\me\source\linked", true, Ctx, isLink: true));

    [Fact]
    public void Prefix_lookalikes_are_not_treated_as_inside()
    {
        Assert.False(DeleteGuard.Under(@"C:\WindowsApps2\x", @"C:\Windows"));
        Assert.True(DeleteGuard.Under(@"C:\Windows\x", @"C:\Windows\"));
        Assert.Null(DeleteGuard.Check(@"C:\Windows.backup-tools\x.txt", false, Ctx));
    }
}
