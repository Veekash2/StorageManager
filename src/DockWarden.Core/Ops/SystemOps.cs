using System.ComponentModel;

namespace DockWarden.Core.Ops;

/// <summary>Everything repair and shrink do to the machine outside docker/wsl. Faked in tests.</summary>
public interface ISystemOps
{
    DateTimeOffset Now { get; }
    /// <summary>"Docker Desktop", "com.docker.*" and "vpnkit*" processes as "name (pid)".</summary>
    IReadOnlyList<string> FindDockerProcesses();
    /// <summary>Kills those processes (whole trees) and waits for them to exit. Returns the ones that could not be stopped.</summary>
    Task<IReadOnlyList<string>> KillDockerProcessesAsync(TimeSpan wait, CancellationToken ct);
    bool DirectoryExists(string path);
    void RenameDirectory(string from, string to);
    bool FileExists(string path);
    /// <summary>True if the file cannot be opened exclusively (still attached by WSL/Hyper-V).</summary>
    bool IsFileLocked(string path);
    long FileLength(string path);
    void StartDetached(string exe);
    Task Delay(TimeSpan t, CancellationToken ct);
}

public sealed class SystemOps : ISystemOps
{
    public DateTimeOffset Now => DateTimeOffset.Now;

    public static bool IsDockerProcess(string name) =>
        name.Equals("Docker Desktop", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("com.docker.", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("vpnkit", StringComparison.OrdinalIgnoreCase);

    private static List<System.Diagnostics.Process> Matching() =>
        System.Diagnostics.Process.GetProcesses().Where(p =>
        {
            try { return IsDockerProcess(p.ProcessName); }
            catch (InvalidOperationException) { return false; }
        }).ToList();

    public IReadOnlyList<string> FindDockerProcesses()
    {
        var list = Matching();
        try { return list.Select(p => $"{p.ProcessName} ({p.Id})").ToList(); }
        finally { list.ForEach(p => p.Dispose()); }
    }

    public async Task<IReadOnlyList<string>> KillDockerProcessesAsync(TimeSpan wait, CancellationToken ct)
    {
        var procs = Matching();
        var failed = new List<string>();
        try
        {
            foreach (var p in procs)
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    failed.Add($"{SafeName(p)} ({p.Id}): {ex.Message}");
                }
            }
            var deadline = DateTimeOffset.Now + wait;
            foreach (var p in procs)
            {
                var left = deadline - DateTimeOffset.Now;
                if (left <= TimeSpan.Zero) break;
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(left);
                    await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                catch (InvalidOperationException) { }
            }
            foreach (var p in procs)
            {
                try { if (!p.HasExited && failed.All(f => !f.Contains($"({p.Id})"))) failed.Add($"{SafeName(p)} ({p.Id}): still running"); }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
            }
        }
        finally { procs.ForEach(p => p.Dispose()); }
        return failed;
    }

    private static string SafeName(System.Diagnostics.Process p)
    {
        try { return p.ProcessName; } catch (InvalidOperationException) { return "?"; }
    }

    public bool DirectoryExists(string path) => Directory.Exists(path);
    public void RenameDirectory(string from, string to) => Directory.Move(from, to);
    public bool FileExists(string path) => File.Exists(path);
    public long FileLength(string path) => new FileInfo(path).Length;

    public bool IsFileLocked(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    public void StartDetached(string exe) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true })?.Dispose();

    public Task Delay(TimeSpan t, CancellationToken ct) => Task.Delay(t, ct);
}

public enum StepStatus { Pending, Running, Done, Warning, Failed, Skipped }

public sealed record StepUpdate(int Index, string Name, StepStatus Status, string Detail);
