namespace DockWarden.Core.Storage;

public static class ScanResults
{
    /// <summary>Totals, largest files and type stats for an already-built tree.</summary>
    public static ScanResult FromTree(DirNode root, TimeSpan duration, int errors, IReadOnlyList<string> samples,
        long cloudFiles, long cloudBytes, bool cancelled = false, bool fromFileTable = false)
    {
        StorageTree.ComputeTotals(root);
        var heap = new PriorityQueue<FileRef, long>();
        var exts = new Dictionary<string, (long Files, long Bytes)>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in StorageTree.AllDirs(root))
            foreach (var f in d.Files)
            {
                var e = f.Extension;
                exts[e] = exts.TryGetValue(e, out var cur) ? (cur.Files + 1, cur.Bytes + f.Size) : (1, f.Size);
                if (f.Size <= 0) continue;
                if (heap.Count < StorageScanner.TopFileCount) heap.Enqueue(new FileRef(d, f), f.Size);
                else if (heap.TryPeek(out _, out var min) && f.Size > min) heap.EnqueueDequeue(new FileRef(d, f), f.Size);
            }
        var top = new List<FileRef>(heap.Count);
        while (heap.TryDequeue(out var f, out _)) top.Add(f);
        top.Reverse();
        return new ScanResult
        {
            Root = root,
            TopFiles = top,
            Extensions = StorageScanner.ToStats(exts),
            Duration = duration,
            Errors = errors,
            ErrorSamples = samples,
            CloudOnlyFiles = cloudFiles,
            CloudOnlyBytes = cloudBytes,
            Cancelled = cancelled,
            FromFileTable = fromFileTable,
        };
    }
}
