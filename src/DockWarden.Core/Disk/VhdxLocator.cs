using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DockWarden.Core.Disk;

public sealed record VhdxInfo(string Path, long FileLength, long SizeOnDisk, DateTime LastWriteTime);

public sealed record DriveSpace(string Root, long FreeBytes, long TotalBytes);

/// <summary>Finds Docker's data disk and reports its real size on disk (handles sparse vhdx files).</summary>
public static partial class VhdxLocator
{
    public static IEnumerable<string> Candidates(string localAppData, string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath)) yield return overridePath;
        var wsl = Path.Combine(localAppData, "Docker", "wsl");
        yield return Path.Combine(wsl, "disk", "docker_data.vhdx"); // current Docker Desktop
        yield return Path.Combine(wsl, "data", "ext4.vhdx");        // older installs
    }

    public static string? Locate(string localAppData, string? overridePath)
    {
        foreach (var c in Candidates(localAppData, overridePath))
            if (File.Exists(c)) return c;

        // Fallback: the largest vhdx under Docker\wsl, skipping the small distro image in wsl\main.
        var wsl = Path.Combine(localAppData, "Docker", "wsl");
        if (!Directory.Exists(wsl)) return null;
        try
        {
            return Directory.EnumerateFiles(wsl, "*.vhdx", SearchOption.AllDirectories)
                .Where(f => !f.Contains(Path.Combine("wsl", "main"), StringComparison.OrdinalIgnoreCase))
                .Select(f => new FileInfo(f))
                .OrderByDescending(f => f.Length)
                .FirstOrDefault()?.FullName;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public static VhdxInfo? Read(string? path)
    {
        if (path is null) return null;
        var fi = new FileInfo(path);
        if (!fi.Exists) return null;
        return new VhdxInfo(fi.FullName, fi.Length, SizeOnDisk(fi.FullName) ?? fi.Length, fi.LastWriteTime);
    }

    public static DriveSpace? ReadDrive(string? path)
    {
        var root = path is null ? null : System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(path));
        root ??= System.IO.Path.GetPathRoot(Environment.SystemDirectory);
        if (root is null) return null;
        try
        {
            var d = new DriveInfo(root);
            return new DriveSpace(d.Name, d.AvailableFreeSpace, d.TotalSize);
        }
        catch (IOException) { return null; }
    }

    /// <summary>Allocated size; for a sparse or compressed file this is smaller than its length.</summary>
    private static long? SizeOnDisk(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var low = GetCompressedFileSizeW(path, out var high);
        if (low == 0xFFFFFFFF && Marshal.GetLastWin32Error() != 0) return null;
        return ((long)high << 32) | low;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetCompressedFileSizeW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetCompressedFileSizeW(string lpFileName, out uint lpFileSizeHigh);
}
