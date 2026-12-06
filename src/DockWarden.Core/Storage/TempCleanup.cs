using System.Diagnostics;
using System.IO.Enumeration;
using DockWarden.Core.Logging;
using DockWarden.Core.Policy;
using DockWarden.Core.Util;

namespace DockWarden.Core.Storage;

/// <summary>Scheduled temp-file cleanup. Off by default. Only the Temp folders, only files untouched for <see cref="MinAgeDays"/>.</summary>
public sealed class TempCleanupSettings : ScheduleSettings
{
    public TempCleanupSettings() => DailyTime = "03:30";

    public int MinAgeDays { get; set; } = 7;
    public bool RemoveEmptyFolders { get; set; } = true;

    public IReadOnlyList<string> Validate()
    {
        var e = ValidateSchedule();
        if (MinAgeDays is < 1 or > 3650) e.Add("Age must be 1–3650 days.");
        return e;
    }

    public string Describe() => $"{DescribeWhen()}: temp files not changed for {MinAgeDays} days" + (RemoveEmptyFolders ? ", then empty folders" : "");
}

public sealed record TempItem(string Path, long Size, DateTime TouchedUtc);

public sealed record TempPlan(string Root, IReadOnlyList<TempItem> Files, int RecentFiles, long RecentBytes)
{
    public long Bytes => Files.Sum(f => f.Size);
}

public sealed record TempRunResult(int Deleted, long Bytes, int InUse, int Denied, int Changed, int FoldersRemoved)
{
    public string Summary =>
        $"{Deleted:N0} temp files removed ({ByteSize.Format(Bytes)})" +
        (FoldersRemoved > 0 ? $", {FoldersRemoved:N0} empty folders" : "") +
        (InUse + Denied + Changed > 0 ? $"; skipped {InUse:N0} in use, {Denied:N0} no access, {Changed:N0} changed since planning" : "");
}

/// <summary>
/// Finds and deletes old files inside a Temp folder. "Old" means neither created nor modified within the age limit
/// (an installer that just unpacked files with old dates isn't touched). Links are never followed; every file is
/// re-checked just before deletion; files in use are skipped.
/// </summary>
public static class TempCleaner
{
    private static EnumerationOptions Options() => new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint, // never descend into junctions/symlinks
        ReturnSpecialDirectories = false,
    };

    /// <summary>The Temp folders DockWarden may clean: the user's %TEMP%, and Windows\Temp only when running as admin.</summary>
    public static IReadOnlyList<string> Roots(bool elevated, string? userTemp = null, string? localAppData = null, string? windowsDir = null)
    {
        userTemp ??= Path.GetTempPath();
        localAppData ??= Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        windowsDir ??= Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var roots = new List<string>();
        if (IsSafeRoot(userTemp, localAppData, windowsDir)) roots.Add(Path.GetFullPath(userTemp).TrimEnd('\\'));
        var winTemp = Path.Combine(windowsDir, "Temp");
        if (elevated && IsSafeRoot(winTemp, localAppData, windowsDir)) roots.Add(winTemp);
        return roots;
    }

    /// <summary>Only a folder named Temp directly inside LocalAppData or the Windows folder, and not a link.</summary>
    public static bool IsSafeRoot(string path, string localAppData, string windowsDir)
    {
        string full;
        try { full = Path.GetFullPath(path).TrimEnd('\\'); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        if (!string.Equals(Path.GetFileName(full), "Temp", StringComparison.OrdinalIgnoreCase)) return false;
        var parent = Path.GetDirectoryName(full)?.TrimEnd('\\') ?? "";
        if (!string.Equals(parent, localAppData.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(parent, windowsDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            return Directory.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static DateTime Touched(DateTime created, DateTime written) => created > written ? created : written;

    public static TempPlan Plan(string root, int minAgeDays, DateTime nowUtc, CancellationToken ct = default)
    {
        var cutoff = nowUtc.AddDays(-minAgeDays);
        var files = new List<TempItem>();
        int recent = 0;
        long recentBytes = 0;
        var e = new FileSystemEnumerable<TempItem>(root,
            (ref FileSystemEntry x) => new TempItem(x.ToFullPath(), x.Length, Touched(x.CreationTimeUtc.UtcDateTime, x.LastWriteTimeUtc.UtcDateTime)),
            Options())
        {
            ShouldIncludePredicate = (ref FileSystemEntry x) => !x.IsDirectory,
        };
        foreach (var item in e)
        {
            ct.ThrowIfCancellationRequested();
            if (item.TouchedUtc <= cutoff) files.Add(item);
            else { recent++; recentBytes += item.Size; }
        }
        files.Sort((a, b) => b.Size.CompareTo(a.Size));
        return new TempPlan(root, files, recent, recentBytes);
    }

    public static TempRunResult Execute(TempPlan plan, int minAgeDays, bool removeEmptyFolders, DateTime nowUtc,
        Action<string>? logRemoved = null, CancellationToken ct = default)
    {
        var cutoff = nowUtc.AddDays(-minAgeDays);
        var rootPrefix = plan.Root.TrimEnd('\\') + "\\";
        int deleted = 0, inUse = 0, denied = 0, changed = 0, folders = 0;
        long bytes = 0;
        foreach (var item in plan.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (!item.Path.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) { changed++; continue; }
            try
            {
                var fi = new FileInfo(item.Path);
                if (!fi.Exists) continue;
                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0 || Touched(fi.CreationTimeUtc, fi.LastWriteTimeUtc) > cutoff) { changed++; continue; }
                var size = fi.Length;
                if (fi.IsReadOnly) fi.IsReadOnly = false;
                fi.Delete();
                deleted++;
                bytes += size;
                logRemoved?.Invoke($"TEMP DELETED {item.Path} ({ByteSize.Format(size)})");
            }
            catch (UnauthorizedAccessException) { denied++; }
            catch (IOException) { inUse++; }
        }

        if (removeEmptyFolders)
        {
            List<string> dirs;
            try
            {
                dirs = new FileSystemEnumerable<string>(plan.Root, (ref FileSystemEntry x) => x.ToFullPath(), Options())
                {
                    ShouldIncludePredicate = (ref FileSystemEntry x) => x.IsDirectory,
                }.ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { dirs = []; }
            foreach (var d in dirs.OrderByDescending(d => d.Length)) // deepest first
            {
                ct.ThrowIfCancellationRequested();
                if (!d.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var di = new DirectoryInfo(d);
                    if ((di.Attributes & FileAttributes.ReparsePoint) != 0 || Touched(di.CreationTimeUtc, DateTime.MinValue) > cutoff) continue;
                    if (di.EnumerateFileSystemInfos().Any()) continue;
                    di.Delete(recursive: false);
                    folders++;
                    logRemoved?.Invoke($"TEMP DELETED empty folder {d}");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        return new TempRunResult(deleted, bytes, inUse, denied, changed, folders);
    }
}

/// <summary>One scheduled or manual temp cleanup run over all allowed roots, logged to the cleanup log.</summary>
public sealed class TempCleanupRunner(AppLog log)
{
    public Task<TempRunResult> RunAsync(TempCleanupSettings s, IReadOnlyList<string> roots, string trigger, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            log.Cleanup($"TEMP CLEANUP ({trigger}) start: {s.Describe()}; folders: {string.Join(", ", roots)}");
            var total = new TempRunResult(0, 0, 0, 0, 0, 0);
            foreach (var root in roots)
            {
                var plan = TempCleaner.Plan(root, s.MinAgeDays, DateTime.UtcNow, ct);
                var r = TempCleaner.Execute(plan, s.MinAgeDays, s.RemoveEmptyFolders, DateTime.UtcNow, log.Cleanup, ct);
                total = new TempRunResult(total.Deleted + r.Deleted, total.Bytes + r.Bytes, total.InUse + r.InUse,
                    total.Denied + r.Denied, total.Changed + r.Changed, total.FoldersRemoved + r.FoldersRemoved);
            }
            log.Cleanup($"TEMP CLEANUP ({trigger}) done in {sw.Elapsed.TotalSeconds:0.0}s: {total.Summary}");
            return total;
        }, ct);
}
