namespace DockWarden.Core.Storage;

/// <summary>One entry as the file system reports it. Size is space used (allocated size for sparse/compressed files).</summary>
public readonly record struct RawEntry(string Name, bool IsDirectory, long Size, long LastWriteUtcTicks, uint Attributes, uint ReparseTag = 0);

/// <summary>Reads one directory. Throws UnauthorizedAccessException / DirectoryNotFoundException / IOException.</summary>
public interface IDirectoryReader
{
    IReadOnlyList<RawEntry> Read(string path);
}

public static class FileAttr
{
    public const uint ReadOnly = 0x1, Hidden = 0x2, System = 0x4, Directory = 0x10;
    public const uint Sparse = 0x200, ReparsePoint = 0x400, Compressed = 0x800, Offline = 0x1000;
    public const uint RecallOnOpen = 0x40000, RecallOnDataAccess = 0x400000;

    /// <summary>OneDrive/cloud placeholders that are not downloaded take no local space.</summary>
    public static bool IsCloudOnly(uint attributes) => (attributes & (Offline | RecallOnOpen | RecallOnDataAccess)) != 0;

    /// <summary>Junctions, symlinks and mount points (name-surrogate reparse tags) are not followed, so nothing is counted twice.</summary>
    public static bool IsLink(uint attributes, uint reparseTag) =>
        (attributes & ReparsePoint) != 0 && (reparseTag & 0x20000000) != 0;
}

[Flags]
public enum DirFlags : byte
{
    None = 0,
    Denied = 1,   // could not be read (partly or fully)
    Link = 2,     // junction/symlink, not followed
}

public readonly record struct FileEntry(string Name, long Size, long LastWriteUtcTicks, bool CloudOnly = false)
{
    public string Extension => ExtensionOf(Name);

    public static string ExtensionOf(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot <= 0 || dot == name.Length - 1 ? "" : name[dot..].ToLowerInvariant();
    }
}

public sealed class DirNode(string name, DirNode? parent)
{
    public string Name { get; } = name;
    public DirNode? Parent { get; internal set; } = parent;
    public List<DirNode> Children { get; } = [];
    public FileEntry[] Files { get; internal set; } = [];
    public long Size { get; internal set; }
    public long FileCount { get; internal set; }
    public long DirCount { get; internal set; }
    public long LastWriteUtcTicks { get; internal set; }
    public DirFlags Flags { get; internal set; }

    public bool IsLink => (Flags & DirFlags.Link) != 0;

    public string FullPath
    {
        get
        {
            if (Parent is null) return Name;
            var parts = new Stack<string>();
            for (var n = this; n.Parent is not null; n = n.Parent) parts.Push(n.Name);
            var root = Root.Name;
            return (root.EndsWith('\\') ? root : root + "\\") + string.Join('\\', parts);
        }
    }

    public DirNode Root
    {
        get { var n = this; while (n.Parent is not null) n = n.Parent; return n; }
    }

    public int Depth { get { var d = 0; for (var n = Parent; n is not null; n = n.Parent) d++; return d; } }

    public bool IsUnder(DirNode ancestor)
    {
        for (var n = this; n is not null; n = n.Parent) if (ReferenceEquals(n, ancestor)) return true;
        return false;
    }

    public override string ToString() => FullPath;
}

public readonly record struct FileRef(DirNode Dir, FileEntry File)
{
    public string FullPath => Combine(Dir.FullPath, File.Name);
    public static string Combine(string dir, string name) => dir.EndsWith('\\') ? dir + name : dir + "\\" + name;
}

public sealed record ExtStat(string Extension, string Category, long Files, long Bytes);

public sealed class ScanProgress
{
    public long Files;
    public long Dirs;
    public long Bytes;
    public int Errors;
    public volatile string Current = "";
}

public sealed class ScanResult
{
    public required DirNode Root { get; init; }
    public required List<FileRef> TopFiles { get; init; }
    public required List<ExtStat> Extensions { get; set; }
    public required TimeSpan Duration { get; init; }
    public int Errors { get; init; }
    public IReadOnlyList<string> ErrorSamples { get; init; } = [];
    public long CloudOnlyFiles { get; init; }
    public long CloudOnlyBytes { get; init; }
    public bool Cancelled { get; init; }

    /// <summary>True when built from the NTFS file table (fast scan) rather than by listing folders.</summary>
    public bool FromFileTable { get; init; }
}
