using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace DockWarden.Core.Process;

/// <summary>
/// Runs a CLI with a hard timeout. On timeout the whole process tree is killed, so a hung
/// docker.exe or wsl.exe can never block the caller. Fully async: safe to await from the UI thread.
/// </summary>
public sealed class ProcessRunner : ICommandRunner
{
    private static readonly TimeSpan StreamDrainGrace = TimeSpan.FromSeconds(2);

    public async Task<CommandResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true, // closed immediately so nothing can wait on a prompt
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in arguments) psi.ArgumentList.Add(arg);
        // wsl.exe writes UTF-16 unless told otherwise.
        psi.Environment["WSL_UTF8"] = "1";

        using var process = new System.Diagnostics.Process { StartInfo = psi };
        var stopwatch = Stopwatch.StartNew();
        try
        {
            if (!process.Start())
                return CommandResult.NotFound($"Could not start {executable}");
        }
        catch (Win32Exception ex)
        {
            return CommandResult.NotFound($"{executable}: {ex.Message}");
        }

        process.StandardInput.Close();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = !cancellationToken.IsCancellationRequested;
            KillTree(process);
        }

        var stdout = await DrainAsync(stdoutTask).ConfigureAwait(false);
        var stderr = await DrainAsync(stderrTask).ConfigureAwait(false);
        stopwatch.Stop();

        if (cancellationToken.IsCancellationRequested && !timedOut)
            cancellationToken.ThrowIfCancellationRequested();

        var exitCode = timedOut ? -1 : SafeExitCode(process);
        return new CommandResult(exitCode, stdout, stderr, timedOut, false, stopwatch.Elapsed);
    }

    private static void KillTree(System.Diagnostics.Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { /* already exited */ }
        catch (Win32Exception) { /* access denied or exiting; nothing more we can do */ }
    }

    private static async Task<string> DrainAsync(Task<string> readTask)
    {
        var finished = await Task.WhenAny(readTask, Task.Delay(StreamDrainGrace)).ConfigureAwait(false);
        return finished == readTask ? await readTask.ConfigureAwait(false) : "";
    }

    private static int SafeExitCode(System.Diagnostics.Process process)
    {
        try { return process.ExitCode; }
        catch (InvalidOperationException) { return -1; }
    }
}
