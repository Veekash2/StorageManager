using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DockWarden.Core.Storage;

/// <summary>
/// Fast read-only directory listing with FindFirstFileExW (basic info, large fetch, \\?\ long paths).
/// Sparse and compressed files report their allocated size.
/// </summary>
public sealed unsafe partial class Win32DirectoryReader : IDirectoryReader
{
    private const int FindExInfoBasic = 1;
    private const int FindExSearchNameMatch = 0;
    private const uint FindFirstExLargeFetch = 2;
    private static readonly nint Invalid = -1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32FindData
    {
        public uint Attributes;
        public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint SizeHigh, SizeLow;
        public uint Reserved0, Reserved1;
        public fixed char FileName[260];
        public fixed char AlternateFileName[14];
    }

    [LibraryImport("kernel32.dll", EntryPoint = "FindFirstFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindFirstFileEx(string fileName, int infoLevel, Win32FindData* data, int searchOp, nint filter, uint flags);

    [LibraryImport("kernel32.dll", EntryPoint = "FindNextFileW", SetLastError = true)]
    private static partial int FindNextFile(nint handle, Win32FindData* data);

    [LibraryImport("kernel32.dll")]
    private static partial int FindClose(nint handle);

    [LibraryImport("kernel32.dll", EntryPoint = "GetCompressedFileSizeW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetCompressedFileSize(string fileName, out uint high);

    public static string LongPath(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + path[2..];
        return @"\\?\" + path;
    }

    public IReadOnlyList<RawEntry> Read(string path)
    {
        var dir = LongPath(path.EndsWith('\\') ? path : path + "\\");
        var list = new List<RawEntry>();
        Win32FindData d;
        var h = FindFirstFileEx(dir + "*", FindExInfoBasic, &d, FindExSearchNameMatch, 0, FindFirstExLargeFetch);
        if (h == Invalid)
        {
            var err = Marshal.GetLastPInvokeError();
            throw err switch
            {
                2 or 18 => new DirectoryNotFoundException("Not found"),
                3 => new DirectoryNotFoundException("Path not found"),
                5 => new UnauthorizedAccessException("Access denied"),
                _ => new IOException(new Win32Exception(err).Message),
            };
        }
        try
        {
            do
            {
                var name = new string(d.FileName);
                if (name is "." or "..") continue;
                var isDir = (d.Attributes & FileAttr.Directory) != 0;
                var size = isDir ? 0 : ((long)d.SizeHigh << 32) | d.SizeLow;
                if (!isDir && (d.Attributes & (FileAttr.Sparse | FileAttr.Compressed)) != 0 && !FileAttr.IsCloudOnly(d.Attributes))
                {
                    var low = GetCompressedFileSize(dir + name, out var high);
                    if (low != uint.MaxValue || Marshal.GetLastPInvokeError() == 0) size = ((long)high << 32) | low;
                }
                var write = ((long)d.WriteHigh << 32) | d.WriteLow;
                // dwReserved0 holds the reparse tag when the reparse-point attribute is set.
                var tag = (d.Attributes & FileAttr.ReparsePoint) != 0 ? d.Reserved0 : 0u;
                list.Add(new RawEntry(name, isDir, size, write <= 0 ? 0 : DateTime.FromFileTimeUtc(write).Ticks, d.Attributes, tag));
            }
            while (FindNextFile(h, &d) != 0);
        }
        finally { _ = FindClose(h); }
        return list;
    }
}
