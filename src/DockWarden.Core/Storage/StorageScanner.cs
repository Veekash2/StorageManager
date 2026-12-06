using System.Collections.Concurrent;
using System.Diagnostics;

namespace DockWarden.Core.Storage;

/// <summary>
/// Parallel, read-only directory scan. Builds a size tree, the largest files and per-extension totals in one pass.
/// Links (junctions/symlinks) are recorded but not followed; cloud-only placeholders count as 0 bytes on disk.
/// </summary>
public sealed class StorageScanner(IDirectoryReader reader)
{
    public const int TopFileCount = 1000;
    private const int MaxErrorSamples = 50;

    public ScanResult Scan(string rootPath, ScanProgress? progress = null, CancellationToken ct = default, int parallelism = 0)
    {
        var sw = Stopwatch.StartNew();
        progress ??= new ScanProgress();
        var root = new DirNode(NormalizeRoot(rootPath), null);
        var queue = new ConcurrentStack<(DirNode Node, string Path)>();
        queue.Push((root, root.Name));
        var pending = 1;
        var workers = parallelism > 0 ? parallelism : Math.Clamp(Environment.ProcessorCount, 2, 16);
        var states = new WorkerState[workers];

        var tasks = new Task[workers];
        for (var w = 0; w < workers; w++)
        {
            var state = states[w] = new WorkerState();
            tasks[w] = Task.Factory.StartNew(() =>
            {
                var spin = new SpinWait();
                while (!ct.IsCancellationRequested)
                {
                    if (queue.TryPop(out var item))
                    {
                        Process(item.Node, item.Path, state, progress, queue, ref pending);
                        if (Interlocked.Decrement(ref pending) == 0) break;
                        spin = default;
                        continue;
                    }
                    if (Volatile.Read(ref pending) == 0) break;
                    spin.SpinOnce();
                }
            }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        try { Task.WaitAll(tasks, CancellationToken.None); }
        catch (AggregateException ae) when (ae.InnerExceptions.All(e => e is OperationCanceledException)) { }

        StorageTree.ComputeTotals(root);

        var top = new PriorityQueue<FileRef, long>();
        var exts = new Dictionary<string, (long Files, long Bytes)>(StringComparer.OrdinalIgnoreCase);
        var errors = 0;
        var samples = new List<string>();
        long cloudFiles = 0, cloudBytes = 0;
        foreach (var s in states)
        {
            while (s.Top.TryDequeue(out var f, out var size)) AddTop(top, f, size);
            foreach (var (k, v) in s.Ext)
            {
                var key = k.ToLowerInvariant();
                exts[key] = exts.TryGetValue(key, out var cur) ? (cur.Files + v.Files, cur.Bytes + v.Bytes) : v;
            }
            errors += s.Errors;
            samples.AddRange(s.ErrorSamples);
            cloudFiles += s.CloudFiles;
            cloudBytes += s.CloudBytes;
        }
        var topList = new List<FileRef>(top.Count);
        while (top.TryDequeue(out var f, out _)) topList.Add(f);
        topList.Reverse();

        return new ScanResult
        {
            Root = root,
            TopFiles = topList,
            Extensions = ToStats(exts),
            Duration = sw.Elapsed,
            Errors = errors,
            ErrorSamples = samples.Take(MaxErrorSamples).ToList(),
            CloudOnlyFiles = cloudFiles,
            CloudOnlyBytes = cloudBytes,
            Cancelled = ct.IsCancellationRequested,
        };
    }

    public static string NormalizeRoot(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        return string.Equals(full, root, StringComparison.OrdinalIgnoreCase) ? full : full.TrimEnd('\\');
    }

    internal static List<ExtStat> ToStats(Dictionary<string, (long Files, long Bytes)> exts) =>
        exts.Select(kv => new ExtStat(kv.Key.Length == 0 ? "(none)" : kv.Key, FileCategories.Of(kv.Key), kv.Value.Files, kv.Value.Bytes))
            .OrderByDescending(e => e.Bytes).ToList();

    private void Process(DirNode node, string path, WorkerState state, ScanProgress progress,
        ConcurrentStack<(DirNode, string)> queue, ref int pending)
    {
        IReadOnlyList<RawEntry> entries;
        try { entries = reader.Read(path); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            node.Flags |= DirFlags.Denied;
            state.Errors++;
            if (state.ErrorSamples.Count < MaxErrorSamples) state.ErrorSamples.Add($"{path}: {ex.Message}");
            Interlocked.Increment(ref progress.Errors);
            return;
        }

        var files = new List<FileEntry>();
        long bytes = 0;
        var extLookup = state.Ext.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var e in entries)
        {
            if (e.Name is "." or "..") continue;
            if (e.IsDirectory)
            {
                var child = new DirNode(e.Name, node) { LastWriteUtcTicks = e.LastWriteUtcTicks };
                node.Children.Add(child);
                if (FileAttr.IsLink(e.Attributes, e.ReparseTag)) { child.Flags |= DirFlags.Link; continue; }
                Interlocked.Increment(ref pending);
                queue.Push((child, FileRef.Combine(path, e.Name)));
                continue;
            }

            var cloud = FileAttr.IsCloudOnly(e.Attributes);
            var size = cloud ? 0 : e.Size;
            if (cloud) { state.CloudFiles++; state.CloudBytes += e.Size; }
            var fe = new FileEntry(e.Name, size, e.LastWriteUtcTicks, cloud);
            files.Add(fe);
            bytes += size;

            var dot = e.Name.LastIndexOf('.');
            var ext = dot <= 0 || dot == e.Name.Length - 1 ? ReadOnlySpan<char>.Empty : e.Name.AsSpan(dot);
            if (extLookup.TryGetValue(ext, out var cur)) extLookup[ext] = (cur.Files + 1, cur.Bytes + size);
            else state.Ext[ext.ToString()] = (1, size);

            if (size > 0) AddTop(state.Top, new FileRef(node, fe), size);
        }
        node.Files = files.ToArray();
        Interlocked.Add(ref progress.Files, files.Count);
        Interlocked.Add(ref progress.Bytes, bytes);
        if ((Interlocked.Increment(ref progress.Dirs) & 255) == 0) progress.Current = path;
    }

    private static void AddTop(PriorityQueue<FileRef, long> heap, FileRef f, long size)
    {
        if (heap.Count < TopFileCount) heap.Enqueue(f, size);
        else if (heap.TryPeek(out _, out var min) && size > min) heap.EnqueueDequeue(f, size);
    }

    private sealed class WorkerState
    {
        public readonly PriorityQueue<FileRef, long> Top = new();
        public readonly Dictionary<string, (long Files, long Bytes)> Ext = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> ErrorSamples = [];
        public int Errors;
        public long CloudFiles, CloudBytes;
    }
}
