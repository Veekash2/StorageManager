using System.Text;
using DockWarden.Core.Storage;
using DockWarden.Core.Util;

namespace DockWarden.App.Storage;

/// <summary>Read-only scan timing and summary for diagnostics (--scan-bench).</summary>
internal static class StorageBench
{
    public static string Run(string path)
    {
        var sb = new StringBuilder();
        var before = GC.GetTotalMemory(true);
        var r = new StorageScanner(new Win32DirectoryReader()).Scan(path);
        var managed = GC.GetTotalMemory(true) - before;
        var peak = System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64;
        var root = r.Root;
        sb.AppendLine($"Scanned {root.FullPath} in {r.Duration.TotalSeconds:0.00}s");
        sb.AppendLine($"Size {ByteSize.Format(root.Size)}  files {root.FileCount:N0}  folders {root.DirCount:N0}  unreadable {r.Errors:N0}");
        sb.AppendLine($"Online-only files {r.CloudOnlyFiles:N0} ({ByteSize.Format(r.CloudOnlyBytes)}) counted as 0");
        sb.AppendLine($"Tree memory ~{ByteSize.Format(managed)}  peak working set {ByteSize.Format(peak)}");
        sb.AppendLine();
        sb.AppendLine("Top folders:");
        foreach (var c in root.Children.Take(15)) sb.AppendLine($"  {ByteSize.Format(c.Size),10}  {c.FullPath}");
        sb.AppendLine("Largest files:");
        foreach (var f in r.TopFiles.Take(15)) sb.AppendLine($"  {ByteSize.Format(f.File.Size),10}  {f.FullPath}");
        sb.AppendLine("Types:");
        foreach (var e in r.Extensions.Take(12)) sb.AppendLine($"  {ByteSize.Format(e.Bytes),10}  {e.Extension,-10} {e.Category,-11} {e.Files:N0} files");
        sb.AppendLine("Space hogs:");
        foreach (var h in HogDetector.Find(r, HogContext.Current()).Take(25)) sb.AppendLine($"  {ByteSize.Format(h.Bytes),10}  {h.Category,-20} {h.Path}");
        sb.AppendLine("Unreadable samples:");
        foreach (var s in r.ErrorSamples.Take(10)) sb.AppendLine("  " + s);
        return sb.ToString();
    }

    private static void Drill(DirNode fast, DirNode? slow, StringBuilder sb, int depth)
    {
        const long GB = 1_000_000_000;
        var diff = fast.Size - (slow?.Size ?? 0);
        if (Math.Abs(diff) < GB) return;
        var deeper = depth < 8 ? fast.Children.Where(c =>
        {
            var s = slow is null ? null : slow.Children.FirstOrDefault(x => string.Equals(x.Name, c.Name, StringComparison.OrdinalIgnoreCase));
            return Math.Abs(c.Size - (s?.Size ?? 0)) >= GB;
        }).ToList() : [];
        if (deeper.Count == 0)
        {
            var flag = slow is null ? "not in normal scan" : (slow.Flags & DirFlags.Denied) != 0 ? "unreadable in normal scan" : "";
            sb.AppendLine($"  {(diff > 0 ? "+" : "")}{ByteSize.Format(diff),10}  fast {ByteSize.Format(fast.Size),10}  files {fast.FileCount,9:N0} vs {slow?.FileCount ?? 0,9:N0}  {fast.FullPath}  {flag}");
            return;
        }
        foreach (var c in deeper)
            Drill(c, slow?.Children.FirstOrDefault(x => string.Equals(x.Name, c.Name, StringComparison.OrdinalIgnoreCase)), sb, depth + 1);
    }

    /// <summary>Fast (file table) vs normal scan of the same drive: timings and per-folder differences.</summary>
    public static string Compare(string drive)
    {
        var sb = new StringBuilder();
        ScanResult fast;
        try { fast = FastScan.ScanAsync(drive, CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception ex) { return "Fast scan failed: " + ex.Message; }
        var fastPeak = System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64;
        var slow = new StorageScanner(new Win32DirectoryReader()).Scan(drive);
        sb.AppendLine($"Fast   {fast.Duration.TotalSeconds,6:0.00}s  {ByteSize.Format(fast.Root.Size),10}  files {fast.Root.FileCount:N0}  folders {fast.Root.DirCount:N0}  bad records {fast.Errors}");
        sb.AppendLine($"Normal {slow.Duration.TotalSeconds,6:0.00}s  {ByteSize.Format(slow.Root.Size),10}  files {slow.Root.FileCount:N0}  folders {slow.Root.DirCount:N0}  unreadable {slow.Errors}");
        sb.AppendLine($"Peak working set after fast scan {ByteSize.Format(fastPeak)}");
        sb.AppendLine();
        sb.AppendLine("Top-level folders (fast vs normal):");
        foreach (var f in fast.Root.Children.Take(25))
        {
            var s = slow.Root.Children.FirstOrDefault(c => string.Equals(c.Name, f.Name, StringComparison.OrdinalIgnoreCase));
            sb.AppendLine($"  {ByteSize.Format(f.Size),10} {(s is null ? "(none)" : ByteSize.Format(s.Size)),10}  {f.Name}");
        }
        sb.AppendLine("Root files (fast):");
        foreach (var f in fast.Root.Files.Take(12)) sb.AppendLine($"  {ByteSize.Format(f.Size),10}  {f.Name}");
        sb.AppendLine("Where they differ most (deepest folders with > 1 GB difference):");
        foreach (var top in fast.Root.Children)
            Drill(top, StorageTree.Find(slow.Root, top.FullPath), sb, 0);
        var probe = new[] { @"Users\veeka\source", @"Users\veeka\Videos", @"Windows\WinSxS", @"Windows\System32", @"Program Files" };
        sb.AppendLine("Probe folders (fast vs normal, files):");
        foreach (var p in probe)
        {
            var a = StorageTree.Find(fast.Root, fast.Root.Name + p);
            var b = StorageTree.Find(slow.Root, slow.Root.Name + p);
            sb.AppendLine($"  {(a is null ? "-" : ByteSize.Format(a.Size)),10} {(b is null ? "-" : ByteSize.Format(b.Size)),10}  {a?.FileCount,10:N0} {b?.FileCount,10:N0}  {p}");
        }
        return sb.ToString();
    }
}
