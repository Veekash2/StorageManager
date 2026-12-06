using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DockWarden.App.Storage;

internal static class FileId
{
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ByHandleFileInformation
    {
        public uint Attributes;
        public long Creation, Access, Write;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle h, out ByHandleFileInformation info);

    /// <summary>NTFS file reference (record number in the low 48 bits).</summary>
    public static long Get(SafeFileHandle h) =>
        GetFileInformationByHandle(h, out var i) ? ((long)i.IndexHigh << 32) | i.IndexLow : throw new IOException("GetFileInformationByHandle failed");
}
