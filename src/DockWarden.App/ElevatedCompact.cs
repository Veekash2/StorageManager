using System.ComponentModel;
using DockWarden.Core;
using DockWarden.Core.Ops;

namespace DockWarden.App;

/// <summary>
/// Starts this same exe elevated (`--shrink-helper vhdx result.json`); Windows shows the UAC prompt here and only here.
/// The helper writes a JSON result that is read back once it exits.
/// </summary>
internal static class ElevatedCompact
{
    public static async Task<HelperResult> RunAsync(string vhdx, CancellationToken ct)
    {
        var exe = Environment.ProcessPath ?? Application.ExecutablePath;
        Directory.CreateDirectory(AppPaths.AppDataDir);
        var resultFile = Path.Combine(AppPaths.AppDataDir, $"shrink-result-{Guid.NewGuid():N}.json");
        var psi = new System.Diagnostics.ProcessStartInfo(exe)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            Arguments = $"--shrink-helper \"{vhdx}\" \"{resultFile}\"",
        };
        try
        {
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return new HelperResult(false, "none", -1, "Could not start the elevated helper.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ShrinkHelper.CompactTimeout + TimeSpan.FromMinutes(5));
            await p.WaitForExitAsync(timeout.Token);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new HelperResult(false, "none", 1223, "The admin prompt was declined. Nothing was compacted.");
        }
        catch (OperationCanceledException)
        {
            return new HelperResult(false, "none", -1, "The elevated helper did not finish in time.");
        }

        try
        {
            if (!File.Exists(resultFile)) return new HelperResult(false, "none", -1, "The elevated helper wrote no result.");
            return HelperResult.FromJson(await File.ReadAllTextAsync(resultFile, ct))
                   ?? new HelperResult(false, "none", -1, "Unreadable helper result.");
        }
        finally
        {
            try { File.Delete(resultFile); } catch (IOException) { }
        }
    }
}
