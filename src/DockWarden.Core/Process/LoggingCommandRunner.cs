using DockWarden.Core.Logging;

namespace DockWarden.Core.Process;

/// <summary>Decorator that records every failed, timed-out or slow CLI call in the problem log.</summary>
public sealed class LoggingCommandRunner(ICommandRunner inner, AppLog log) : ICommandRunner
{
    private static readonly TimeSpan SlowCall = TimeSpan.FromSeconds(15);

    public async Task<CommandResult> RunAsync(
        string executable, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var result = await inner.RunAsync(executable, arguments, timeout, cancellationToken).ConfigureAwait(false);
        var command = Describe(executable, arguments);

        if (result.ExecutableNotFound)
            log.Problem("cli", $"{command}: executable not found", result.StdErr);
        else if (result.TimedOut)
            log.Problem("cli", $"{command}: timed out after {timeout.TotalSeconds:0}s (process tree killed)");
        else if (result.ExitCode != 0)
            log.Problem("cli", $"{command}: exit code {result.ExitCode}", FirstLines(result.StdErr, 6));
        else if (result.Elapsed > SlowCall)
            log.Warn("cli", $"{command}: slow ({result.Elapsed.TotalSeconds:0.0}s)");

        return result;
    }

    public static string Describe(string executable, IReadOnlyList<string> arguments)
    {
        var exe = Path.GetFileNameWithoutExtension(executable);
        // Keep the subcommand words, drop long ID lists so messages dedupe well.
        var shown = arguments.TakeWhile(a => !(a.Length >= 12 && a.All(Uri.IsHexDigit))).Take(6);
        return exe + " " + string.Join(' ', shown);
    }

    private static string FirstLines(string text, int n) =>
        string.Join(Environment.NewLine, text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(n).Select(l => l.TrimEnd()));
}
