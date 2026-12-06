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
}
