using System.Diagnostics;

namespace DockWarden.Core.Storage.Mft;

/// <summary>Every MFT record as parallel arrays (index = record number). Turned into a <see cref="DirNode"/> tree by <see cref="BuildTree"/>.</summary>
public sealed class FlatTable
{
    public const byte InUse = 1, Dir = 2, Link = 4, CloudOnly = 8;
    public const int RootRecord = 5;
    private const string Magic = "DWMFT1";

    public FlatTable(int count)
    {
        Count = count;
        Flags = new byte[count];
        Parent = new int[count];
        Size = new long[count];
        LastWrite = new long[count];
        Names = new string?[count];
        Extra = new long[count];
        DosName = new bool[count];
    }

    public int Count { get; }
    public byte[] Flags { get; }
    public int[] Parent { get; }
    public long[] Size { get; }
    public long[] LastWrite { get; }  // FILETIME (UTC)
    public string?[] Names { get; }
    /// <summary>Bytes in Windows' WOF compressed stream (added to the file's size).</summary>
    public long[] Extra { get; }
    internal bool[] DosName { get; }
    public int Errors { get; set; }
    public TimeSpan Duration { get; set; }

    public void Save(Stream s)
    {
        using var w = new BinaryWriter(s, System.Text.Encoding.UTF8, leaveOpen: true);
        w.Write(Magic);
        w.Write(Count);
        w.Write(Errors);
        w.Write(Duration.Ticks);
        for (var i = 0; i < Count; i++)
        {
            var ok = (Flags[i] & InUse) != 0 && Names[i] is not null;
            w.Write(ok ? Flags[i] : (byte)0);
            if (!ok) continue;
            w.Write(Parent[i]);
            w.Write(Size[i] + Extra[i]);
            w.Write(LastWrite[i]);
            w.Write(Names[i]!);
        }
    }

    public static FlatTable Load(Stream s)
    {
        using var r = new BinaryReader(s, System.Text.Encoding.UTF8, leaveOpen: true);
        if (r.ReadString() != Magic) throw new InvalidDataException("Not a DockWarden scan file.");
        var t = new FlatTable(r.ReadInt32()) { Errors = r.ReadInt32(), Duration = TimeSpan.FromTicks(r.ReadInt64()) };
        for (var i = 0; i < t.Count; i++)
        {
            t.Flags[i] = r.ReadByte();
            if (t.Flags[i] == 0) continue;
            t.Parent[i] = r.ReadInt32();
            t.Size[i] = r.ReadInt64();
            t.LastWrite[i] = r.ReadInt64();
            t.Names[i] = r.ReadString();
        }
        return t;
    }

    private static long ToTicks(long fileTime)
    {
        if (fileTime <= 0 || fileTime > DateTime.MaxValue.ToFileTimeUtc()) return 0;
        return DateTime.FromFileTimeUtc(fileTime).Ticks;
    }

    /// <summary>
    /// Builds the folder tree for a volume (rootPath like "C:\") and returns the subtree for <paramref name="scanPath"/>.
    /// Records not reachable from the root (orphans/metadata) are left out.
    /// </summary>
    public ScanResult BuildTree(string rootPath, string? scanPath = null)
    {
        var sw = Stopwatch.StartNew();
        var n = Count;
        var dirs = new DirNode?[n];
        var root = new DirNode(StorageScanner.NormalizeRoot(rootPath), null);
        if (RootRecord < n) dirs[RootRecord] = root;
        bool Used(int i) => (Flags[i] & InUse) != 0 && Names[i] is not null;

        for (var i = 0; i < n; i++)
        {
            if (i == RootRecord || !Used(i) || (Flags[i] & Dir) == 0) continue;
            var d = new DirNode(Names[i]!, null) { LastWriteUtcTicks = ToTicks(LastWrite[i]) };
            if ((Flags[i] & Link) != 0) d.Flags |= DirFlags.Link;
            dirs[i] = d;
        }
        for (var i = 0; i < n; i++)
        {
            if (i == RootRecord || dirs[i] is not { } d) continue;
            var p = Parent[i];
            if ((uint)p < (uint)n && p != i && dirs[p] is { } parent)
            {
                d.Parent = parent;
                parent.Children.Add(d);
            }
        }

        // Two passes so every folder gets an exactly-sized file array (no list growth: keeps peak memory down).
        bool IsFile(int i) => Used(i) && (Flags[i] & Dir) == 0 && (uint)Parent[i] < (uint)n && dirs[Parent[i]] is not null;
        var counts = new int[n];
        for (var i = 0; i < n; i++) if (IsFile(i)) counts[Parent[i]]++;
        for (var i = 0; i < n; i++) if (counts[i] > 0) dirs[i]!.Files = new FileEntry[counts[i]];
        long cloudFiles = 0, cloudBytes = 0;
        for (var i = 0; i < n; i++)
        {
            if (!IsFile(i)) continue;
            var p = Parent[i];
            var size = Size[i] + Extra[i];
            var cloud = (Flags[i] & CloudOnly) != 0;
            if (cloud) { cloudFiles++; cloudBytes += size; }
            dirs[p]!.Files[--counts[p]] = new FileEntry(Names[i]!, cloud ? 0 : size, ToTicks(LastWrite[i]), cloud);
        }

        // Cut away cycles/orphans: only what hangs under the root counts.
        var top = root;
        if (scanPath is not null)
        {
            var normalized = StorageScanner.NormalizeRoot(scanPath);
            if (!string.Equals(normalized.TrimEnd('\\'), root.Name.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                StorageTree.ComputeTotals(root);
                var sub = StorageTree.Find(root, normalized) ?? throw new DirectoryNotFoundException(scanPath);
                top = new DirNode(sub.FullPath, null) { LastWriteUtcTicks = sub.LastWriteUtcTicks, Files = sub.Files };
                foreach (var c in sub.Children) { c.Parent = top; top.Children.Add(c); }
            }
        }

        var result = ScanResults.FromTree(top, Duration + sw.Elapsed, Errors, [], cloudFiles, cloudBytes, fromFileTable: true);
        return result;
    }
}
