namespace DockWarden.Core.Storage;

public sealed record Hog(string Category, string Path, long Bytes, string Advice, DirNode? Dir = null, FileRef? File = null);

public sealed record HogContext(string WindowsDir, string UserProfile, string LocalAppData, string TempDir)
{
    public static HogContext Current() => new(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        System.IO.Path.GetTempPath().TrimEnd('\\'));
}

/// <summary>Points out well-known space users and what to do about them. Advice only; it never deletes anything.</summary>
public static class HogDetector
{
    public const long MinBytes = 100_000_000;

    private static readonly (string Name, string Category, string Advice, long Min)[] NamedDirs =
    [
        ("node_modules", "node_modules", "Recreated by npm/pnpm/yarn install. Safe to delete for projects you aren't working on.", 50_000_000),
        (".venv", "Python venv", "Recreated from requirements. Safe to delete for idle projects.", 200_000_000),
        ("venv", "Python venv", "Recreated from requirements. Safe to delete for idle projects.", 200_000_000),
    ];

    public static List<Hog> Find(ScanResult scan, HogContext ctx)
    {
        var hogs = new List<Hog>();
        var root = scan.Root;
        var rootPath = root.Name.EndsWith('\\') ? root.Name : root.Name + "\\";
        var drive = Path.GetPathRoot(root.Name) ?? rootPath;

        void PathRule(string path, string category, string advice)
        {
            var d = StorageTree.Find(root, path);
            if (d is not null && d.Size >= MinBytes) hogs.Add(new Hog(category, d.FullPath, d.Size, advice, d));
        }

        PathRule(ctx.TempDir, "Temp files", "Leftovers from installers and apps. Clear via Settings > System > Storage > Temporary files.");
        PathRule(Path.Combine(ctx.WindowsDir, "Temp"), "Temp files", "Windows temp. Clear via Settings > System > Storage > Temporary files.");
        PathRule(Path.Combine(ctx.WindowsDir, "SoftwareDistribution", "Download"), "Windows Update", "Update downloads. Use Disk Cleanup > Clean up system files.");
        PathRule(Path.Combine(ctx.WindowsDir, "WinSxS"), "Windows components", "Don't delete. Hard links make it look bigger than it is. Shrink with: DISM /Online /Cleanup-Image /StartComponentCleanup");
        PathRule(Path.Combine(ctx.WindowsDir, "Installer"), "Windows Installer cache", "Don't delete by hand; programs need it to repair/uninstall.");
        PathRule(drive + "Windows.old", "Previous Windows", "Remove with Disk Cleanup > Clean up system files > Previous Windows installation(s).");
        PathRule(drive + "$Recycle.Bin", "Recycle Bin", "Empty the Recycle Bin.");
        PathRule(Path.Combine(ctx.LocalAppData, "npm-cache"), "Package cache", "npm cache. Clear with: npm cache clean --force");
        PathRule(Path.Combine(ctx.LocalAppData, "pnpm", "store"), "Package cache", "pnpm store. Clear unused with: pnpm store prune");
        PathRule(Path.Combine(ctx.LocalAppData, "Yarn", "Cache"), "Package cache", "Yarn cache. Clear with: yarn cache clean");
        PathRule(Path.Combine(ctx.LocalAppData, "pip", "cache"), "Package cache", "pip cache. Clear with: pip cache purge");
        PathRule(Path.Combine(ctx.UserProfile, ".nuget", "packages"), "Package cache", "NuGet cache. Clear with: dotnet nuget locals all --clear");
        PathRule(Path.Combine(ctx.UserProfile, ".gradle", "caches"), "Package cache", "Gradle cache. Safe to delete; re-downloaded on next build.");
        PathRule(Path.Combine(ctx.UserProfile, ".m2", "repository"), "Package cache", "Maven repository. Safe to delete; re-downloaded on next build.");
        PathRule(Path.Combine(ctx.LocalAppData, "CrashDumps"), "Crash dumps", "Old crash dumps. Safe to delete.");
        PathRule(Path.Combine(ctx.UserProfile, "Downloads"), "Downloads", "Old installers and archives pile up here. Sort the Largest files tab by folder.");

        // Files in the drive root (only when the scan is a whole drive).
        if (root.Parent is null && string.Equals(rootPath, drive, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var f in root.Files)
            {
                var advice = f.Name.ToLowerInvariant() switch
                {
                    "hiberfil.sys" => "Hibernation file. If you don't use hibernate or fast startup: powercfg /h off (admin).",
                    "pagefile.sys" => "Page file, managed by Windows (System > Advanced > Performance > Virtual memory). Don't delete.",
                    "swapfile.sys" => "Swap file for Store apps, managed by Windows. Don't delete.",
                    _ => null,
                };
                if (advice is not null && f.Size >= MinBytes) hogs.Add(new Hog("System file", FileRef.Combine(root.Name, f.Name), f.Size, advice, File: new FileRef(root, f)));
            }
        }

        // Virtual disks among the largest files.
        foreach (var f in scan.TopFiles)
        {
            if (f.File.Size < MinBytes || !StorageTree.IsAttached(f.Dir, root)) continue;
            var ext = f.File.Extension;
            if (ext is not (".vhdx" or ".vhd" or ".avhdx" or ".vmdk" or ".qcow2")) continue;
            var path = f.FullPath;
            var advice =
                f.File.Name.Equals("docker_data.vhdx", StringComparison.OrdinalIgnoreCase) || path.Contains(@"\Docker\wsl\", StringComparison.OrdinalIgnoreCase)
                    ? "Docker's disk. Use DockWarden Cleanup, then Shrink disk to give the space back."
                    : f.File.Name.Equals("ext4.vhdx", StringComparison.OrdinalIgnoreCase)
                        ? "WSL distro disk. Clean up inside the distro, then compact it (wsl --manage <distro> --set-sparse true, or Optimize-VHD)."
                        : "Virtual machine disk. Remove or compact it from the VM software that owns it.";
            hogs.Add(new Hog("Virtual disk", path, f.File.Size, advice, File: f));
        }

        // Named folders anywhere (outermost match only, so nested node_modules aren't double counted).
        var stack = new Stack<DirNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            var rule = NamedDirs.FirstOrDefault(r => string.Equals(r.Name, d.Name, StringComparison.OrdinalIgnoreCase));
            if (rule.Name is not null && d.Parent is not null)
            {
                // Global npm packages (AppData/Roaming/npm/node_modules) are installed tools, not project leftovers.
                var global = string.Equals(d.Parent.Name, "npm", StringComparison.OrdinalIgnoreCase);
                if (d.Size >= rule.Min && !global) hogs.Add(new Hog(rule.Category, d.FullPath, d.Size, rule.Advice, d));
                continue;
            }
            foreach (var c in d.Children) stack.Push(c);
        }

        return hogs
            .GroupBy(h => h.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .OrderByDescending(h => h.Bytes).ToList();
    }
}
