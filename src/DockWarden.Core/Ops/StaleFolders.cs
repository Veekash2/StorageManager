using System.Text.RegularExpressions;
using DockWarden.Core.Logging;
using DockWarden.Core.Util;

namespace DockWarden.Core.Ops;

public sealed record StaleFolder(string Path, string Name, DateTime LastWrite, long SizeBytes);

/// <summary>
/// Old copies left by repairs: run.stale-*, run.broken-*, docker-secrets-engine.stale-* in %LOCALAPPDATA%\Docker.
/// Never matches the live "run" or "docker-secrets-engine" folders. Deleting needs the user's confirmation.
/// </summary>
public static partial class StaleFolders
{
    [GeneratedRegex(@"^(run|docker-secrets-engine)\..*\b(stale|broken)", RegexOptions.IgnoreCase)]
    private static partial Regex Pattern();

    public static bool IsStaleName(string name) => Pattern().IsMatch(name);

    public static IReadOnlyList<StaleFolder> Find(string dockerLocalDir)
    {
        if (!Directory.Exists(dockerLocalDir)) return [];
        return new DirectoryInfo(dockerLocalDir).EnumerateDirectories()
            .Where(d => IsStaleName(d.Name))
            .Select(d => new StaleFolder(d.FullName, d.Name, d.LastWriteTime, SafeSize(d)))
            .OrderByDescending(f => f.LastWrite)
            .ToList();
    }

    /// <summary>Everything except the newest <paramref name="keepNewest"/> (kept in case the latest repair needs undoing).</summary>
    public static IReadOnlyList<StaleFolder> SelectForDeletion(IReadOnlyList<StaleFolder> all, int keepNewest = 3) =>
        all.OrderByDescending(f => f.LastWrite).Skip(keepNewest).ToList();

    public static (int Deleted, long Bytes, IReadOnlyList<string> Errors) Delete(IReadOnlyList<StaleFolder> folders, string dockerLocalDir, AppLog log)
    {
        var errors = new List<string>();
        var deleted = 0;
        long bytes = 0;
        var root = Path.GetFullPath(dockerLocalDir).TrimEnd('\\') + "\\";
        foreach (var f in folders)
        {
            var full = Path.GetFullPath(f.Path);
            // Belt and braces: only direct children of the Docker folder with a stale/broken name.
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                Path.GetDirectoryName(full)!.TrimEnd('\\') + "\\" != root ||
                !IsStaleName(Path.GetFileName(full)))
            {
                errors.Add($"{f.Name}: refused (not a stale folder in {dockerLocalDir})");
                continue;
            }
            try
            {
                Directory.Delete(full, recursive: true);
                deleted++;
                bytes += f.SizeBytes;
                log.Cleanup($"  STALE FOLDER deleted {f.Name} ({ByteSize.Format(f.SizeBytes)})");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{f.Name}: {ex.Message}");
                log.Problem("stale-folders", $"Could not delete {f.Name}", ex.Message);
            }
        }
        log.Cleanup($"STALE FOLDERS: {deleted} deleted, {ByteSize.Format(bytes)}; {errors.Count} error(s)");
        return (deleted, bytes, errors);
    }

    private static long SafeSize(DirectoryInfo d)
    {
        try { return d.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }
}
