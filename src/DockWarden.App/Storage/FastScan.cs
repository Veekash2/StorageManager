using System.ComponentModel;
using System.Security.Principal;
using DockWarden.Core;
using DockWarden.Core.Storage;
using DockWarden.Core.Storage.Mft;

namespace DockWarden.App.Storage;

/// <summary>
/// Fast whole-volume scan from the NTFS file table. Runs in-process when DockWarden is already elevated; otherwise
/// starts this exe elevated (one UAC prompt) with --mft-scan, which only reads the volume and writes a temp file.
/// </summary>
internal static class FastScan
{
    public static bool IsElevated
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public static bool Supports(string drivePath)
    {
        try
        {
            var d = new DriveInfo(drivePath);
            return d.IsReady && d.DriveFormat == "NTFS" && d.Name.Length == 3;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return false; }
    }

    public sealed class Declined() : Exception("The admin prompt was declined. Nothing was scanned.");

    /// <summary>Helper-process entry: read the volume's file table, write it to <paramref name="outFile"/>. Exit code 0 on success.</summary>
    public static int RunHelper(string drive, string outFile)
    {
        try
        {
            using var vol = new Win32VolumeReader(drive[0]);
            var table = new MftScanner(vol).Scan();
            var tmp = outFile + ".part";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20)) table.Save(fs);
            File.Move(tmp, outFile, overwrite: true);
            return 0;
        }
        catch (Exception ex)
        {
            try { File.WriteAllText(outFile + ".err", ex.GetType().Name + ": " + ex.Message); } catch (IOException) { }
            return 1;
        }
    }

    public static async Task<FlatTable> ReadTableAsync(string drive, CancellationToken ct)
    {
        if (IsElevated)
            return await Task.Run(() =>
            {
                using var vol = new Win32VolumeReader(drive[0]);
                return new MftScanner(vol).Scan(ct);
            }, ct);

        var dir = Path.Combine(AppPaths.AppDataDir, "tmp");
        Directory.CreateDirectory(dir);
        var outFile = Path.Combine(dir, $"mft-{Guid.NewGuid():N}.bin");
        var psi = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath ?? Application.ExecutablePath)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            Arguments = $"--mft-scan {drive[0]} \"{outFile}\"",
        };
        try
        {
            using var p = System.Diagnostics.Process.Start(psi) ?? throw new IOException("Could not start the admin helper.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            await p.WaitForExitAsync(timeout.Token);
            if (File.Exists(outFile + ".err")) throw new IOException("Fast scan failed: " + await File.ReadAllTextAsync(outFile + ".err", ct));
            if (!File.Exists(outFile)) throw new IOException("The admin helper wrote no result.");
            return await Task.Run(() =>
            {
                using var fs = new FileStream(outFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
                return FlatTable.Load(fs);
            }, ct);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { throw new Declined(); }
        finally
        {
            foreach (var f in new[] { outFile, outFile + ".err", outFile + ".part" })
                try { File.Delete(f); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public static async Task<ScanResult> ScanAsync(string drive, CancellationToken ct)
    {
        var table = await ReadTableAsync(drive, ct);
        var result = await Task.Run(() => table.BuildTree(drive), ct);
        table = null; // the flat table is several hundred MB; let it go before the UI fills
        GC.Collect(2, GCCollectionMode.Aggressive, true, true);
        return result;
    }
}
