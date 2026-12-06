namespace DockWarden.Core.Storage;

/// <summary>Operations on a scanned tree: totals, lookup, search, and keeping sizes right after a delete.</summary>
public static class StorageTree
{
    /// <summary>Bottom-up sizes/counts, then children and files sorted largest first.</summary>
    public static void ComputeTotals(DirNode root)
    {
        var order = new List<DirNode>();
        var stack = new Stack<DirNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            order.Add(n);
            foreach (var c in n.Children) stack.Push(c);
        }
        // Ignore bogus future timestamps (some files carry dates like 2104) so they don't become every parent's "modified".
        var future = DateTime.UtcNow.AddDays(2).Ticks;
        for (var i = order.Count - 1; i >= 0; i--)
        {
            var n = order[i];
            long size = 0, files = n.Files.Length, dirs = n.Children.Count, last = n.LastWriteUtcTicks > future ? 0 : n.LastWriteUtcTicks;
            foreach (var f in n.Files) { size += f.Size; if (f.LastWriteUtcTicks > last && f.LastWriteUtcTicks <= future) last = f.LastWriteUtcTicks; }
            foreach (var c in n.Children)
            {
                size += c.Size; files += c.FileCount; dirs += c.DirCount;
                if (c.LastWriteUtcTicks > last) last = c.LastWriteUtcTicks;
            }
            n.Size = size; n.FileCount = files; n.DirCount = dirs; n.LastWriteUtcTicks = last;
            n.Children.Sort((a, b) => b.Size.CompareTo(a.Size));
            Array.Sort(n.Files, (a, b) => b.Size.CompareTo(a.Size));
        }
    }

    public static IEnumerable<DirNode> AllDirs(DirNode root)
    {
        var stack = new Stack<DirNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            yield return n;
            for (var i = n.Children.Count - 1; i >= 0; i--) stack.Push(n.Children[i]);
        }
    }

    /// <summary>Finds the directory for a full path inside this tree (case-insensitive), or null.</summary>
    public static DirNode? Find(DirNode root, string path)
    {
        var full = StorageScanner.NormalizeRoot(path);
        var rootName = root.Name.TrimEnd('\\');
        if (string.Equals(full.TrimEnd('\\'), rootName, StringComparison.OrdinalIgnoreCase)) return root;
        if (!full.StartsWith(rootName + "\\", StringComparison.OrdinalIgnoreCase)) return null;
        var node = root;
        foreach (var part in full[(rootName.Length + 1)..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            node = node.Children.FirstOrDefault(c => string.Equals(c.Name, part, StringComparison.OrdinalIgnoreCase));
            if (node is null) return null;
        }
        return node;
    }

    public sealed record SearchHit(DirNode Dir, FileEntry? File, long Size)
    {
        public string Name => File?.Name ?? Dir.Name;
        public string FullPath => File is { } f ? FileRef.Combine(Dir.FullPath, f.Name) : Dir.FullPath;
    }

    /// <summary>Folders and files whose name contains the text (case-insensitive), largest first.</summary>
    public static List<SearchHit> Search(DirNode root, string text, int max = 2000, CancellationToken ct = default)
    {
        var hits = new List<SearchHit>();
        if (string.IsNullOrWhiteSpace(text)) return hits;
        text = text.Trim();
        foreach (var d in AllDirs(root))
        {
            ct.ThrowIfCancellationRequested();
            if (d.Parent is not null && d.Name.Contains(text, StringComparison.OrdinalIgnoreCase)) hits.Add(new SearchHit(d, null, d.Size));
            foreach (var f in d.Files)
                if (f.Name.Contains(text, StringComparison.OrdinalIgnoreCase)) hits.Add(new SearchHit(d, f, f.Size));
        }
        return hits.OrderByDescending(h => h.Size).Take(max).ToList();
    }

    public static List<ExtStat> ExtensionStats(DirNode root)
    {
        var exts = new Dictionary<string, (long Files, long Bytes)>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in AllDirs(root))
            foreach (var f in d.Files)
            {
                var e = f.Extension;
                exts[e] = exts.TryGetValue(e, out var cur) ? (cur.Files + 1, cur.Bytes + f.Size) : (1, f.Size);
            }
        return StorageScanner.ToStats(exts);
    }

    /// <summary>Removes a directory after it was deleted on disk and subtracts its totals from every ancestor.</summary>
    public static void RemoveDir(DirNode dir)
    {
        var parent = dir.Parent ?? throw new InvalidOperationException("The scan root can't be removed.");
        if (!parent.Children.Remove(dir)) return;
        for (var n = parent; n is not null; n = n.Parent)
        {
            n.Size -= dir.Size;
            n.FileCount -= dir.FileCount;
            n.DirCount -= dir.DirCount + 1;
        }
        dir.Parent = null;
    }

    public static void RemoveFile(DirNode dir, FileEntry file)
    {
        var i = Array.IndexOf(dir.Files, file);
        if (i < 0) return;
        dir.Files = [.. dir.Files[..i], .. dir.Files[(i + 1)..]];
        for (var n = dir; n is not null; n = n.Parent) { n.Size -= file.Size; n.FileCount--; }
    }

    /// <summary>True if the file or folder is still part of the tree (not removed since the scan).</summary>
    public static bool IsAttached(DirNode dir, DirNode root) => dir.IsUnder(root);
}
