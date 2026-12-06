using Microsoft.Win32.SafeHandles;

namespace DockWarden.Core.Storage.Mft;

/// <summary>Opens a volume like \\.\C: for raw READ access only (shared read/write so nothing is locked). Needs admin.</summary>
public sealed class Win32VolumeReader : IVolumeReader, IDisposable
{
    private readonly SafeFileHandle _handle;

    public Win32VolumeReader(char driveLetter)
    {
        if (!char.IsAsciiLetter(driveLetter)) throw new ArgumentException("Drive letter expected.", nameof(driveLetter));
        _handle = File.OpenHandle($@"\\.\{char.ToUpperInvariant(driveLetter)}:", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    }

    public void Read(long offset, Span<byte> buffer)
    {
        var done = 0;
        while (done < buffer.Length)
        {
            var n = RandomAccess.Read(_handle, buffer[done..], offset + done);
            if (n <= 0) throw new EndOfStreamException($"Volume read ended at offset {offset + done}.");
            done += n;
        }
    }

    public void Dispose() => _handle.Dispose();
}
