namespace DockWarden.Core.Process;

/// <summary>Outcome of one external CLI call. Never throws for timeouts or missing executables.</summary>
public sealed record CommandResult(
    int ExitCode,
    string StdOut,
    string StdErr,
    bool TimedOut,
    bool ExecutableNotFound,
    TimeSpan Elapsed)
{
    public bool Succeeded => !TimedOut && !ExecutableNotFound && ExitCode == 0;

    public static CommandResult NotFound(string message) =>
        new(-1, "", message, TimedOut: false, ExecutableNotFound: true, TimeSpan.Zero);

    public static CommandResult Ok(string stdout) =>
        new(0, stdout, "", false, false, TimeSpan.Zero);

    public static CommandResult Fail(int exitCode, string stderr) =>
        new(exitCode, "", stderr, false, false, TimeSpan.Zero);

    public static CommandResult Timeout() =>
        new(-1, "", "", TimedOut: true, ExecutableNotFound: false, TimeSpan.Zero);
}

/// <summary>Abstraction over external processes so parsing and policy can be tested with fake output.</summary>
public interface ICommandRunner
{
    Task<CommandResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
}
