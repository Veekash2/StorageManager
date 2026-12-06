using System.Text.Json;
using DockWarden.Core.Process;

namespace DockWarden.Core.Ops;

public sealed record HelperResult(bool Success, string Method, int ExitCode, string Output)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static HelperResult? FromJson(string s)
    {
        try { return JsonSerializer.Deserialize<HelperResult>(s, Json); }
        catch (JsonException) { return null; }
    }
}

/// <summary>
/// Runs in the elevated `DockWarden.exe --shrink-helper` process and does only the compaction.
/// Tries Hyper-V's Optimize-VHD (attach read-only, Full, always detach); falls back to diskpart
/// (attach readonly, compact, always detach).
/// </summary>
public sealed class ShrinkHelper(ICommandRunner runner, string tempDir)
{
    public static readonly TimeSpan CompactTimeout = TimeSpan.FromMinutes(90);

    public static bool IsAcceptablePath(string path) =>
        Path.IsPathFullyQualified(path) &&
        path.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase) &&
        !path.Contains('"') && !path.Contains('\n');

    public async Task<HelperResult> CompactAsync(string vhdx, CancellationToken ct = default)
    {
        if (!IsAcceptablePath(vhdx))
            return new HelperResult(false, "none", -1, "Refused: not a full .vhdx path");

        var hv = await runner.RunAsync(PowerShellExe, ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", HyperVScript(vhdx)],
            CompactTimeout, ct).ConfigureAwait(false);
        if (hv.Succeeded)
            return new HelperResult(true, "Optimize-VHD -Mode Full", 0, Tail(hv.StdOut + hv.StdErr));

        var hvWhy = hv.TimedOut ? "timed out" : Tail(hv.StdErr + hv.StdOut);
        var dp = await DiskpartAsync(vhdx, ct).ConfigureAwait(false);
        return dp with { Output = $"Optimize-VHD failed ({hvWhy}); diskpart: {dp.Output}" };
    }

    public static string HyperVScript(string vhdx)
    {
        var p = vhdx.Replace("'", "''");
        return "$ErrorActionPreference='Stop'; Import-Module Hyper-V; " +
               $"Mount-VHD -Path '{p}' -ReadOnly; " +
               $"try {{ Optimize-VHD -Path '{p}' -Mode Full }} finally {{ Dismount-VHD -Path '{p}' }}";
    }

    public static string DiskpartCompactScript(string vhdx) =>
        $"select vdisk file=\"{vhdx}\"\r\nattach vdisk readonly\r\ncompact vdisk\r\ndetach vdisk\r\nexit\r\n";

    public static string DiskpartDetachScript(string vhdx) =>
        $"select vdisk file=\"{vhdx}\"\r\ndetach vdisk\r\nexit\r\n";

    private async Task<HelperResult> DiskpartAsync(string vhdx, CancellationToken ct)
    {
        Directory.CreateDirectory(tempDir);
        var script = Path.Combine(tempDir, $"dockwarden-compact-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(script, DiskpartCompactScript(vhdx), ct).ConfigureAwait(false);
        try
        {
            var r = await runner.RunAsync(DiskpartExe, ["/s", script], CompactTimeout, ct).ConfigureAwait(false);
            var ok = r.Succeeded && r.StdOut.Contains("successfully compacted", StringComparison.OrdinalIgnoreCase);
            if (!ok)
            {
                // Never leave the disk attached: Docker could not start.
                var detach = Path.Combine(tempDir, $"dockwarden-detach-{Guid.NewGuid():N}.txt");
                await File.WriteAllTextAsync(detach, DiskpartDetachScript(vhdx), ct).ConfigureAwait(false);
                try { await runner.RunAsync(DiskpartExe, ["/s", detach], TimeSpan.FromMinutes(2), ct).ConfigureAwait(false); }
                finally { TryDelete(detach); }
            }
            return new HelperResult(ok, "diskpart compact vdisk", r.ExitCode, r.TimedOut ? "timed out" : Tail(r.StdOut + r.StdErr));
        }
        finally { TryDelete(script); }
    }

    public static string PowerShellExe => Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
    public static string DiskpartExe => Path.Combine(Environment.SystemDirectory, "diskpart.exe");

    private static string Tail(string s)
    {
        var t = s.Trim();
        return t.Length <= 1500 ? t : "…" + t[^1500..];
    }

    private static void TryDelete(string f)
    {
        try { File.Delete(f); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
