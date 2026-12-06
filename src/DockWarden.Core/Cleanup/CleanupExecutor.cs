using DockWarden.Core.Docker;
using DockWarden.Core.Logging;
using DockWarden.Core.Util;

namespace DockWarden.Core.Cleanup;

/// <summary>
/// Runs a plan the user reviewed. Before anything is removed the state is read again and re-planned with the
/// same options; an item runs only if the fresh plan still contains it with the identical command. Anything that
/// started running, gained a user, or was added to the allow-list since the preview is skipped.
/// Every command passes <see cref="CommandGuard"/>. Every outcome is logged.
/// </summary>
public sealed class CleanupExecutor(DockerCli docker, AppLog log)
{
    public async Task<CleanupRun> ExecuteAsync(
        CleanupPlan reviewed,
        Func<CancellationToken, Task<CleanupInput>> freshInput,
        IReadOnlyList<string> protectedImagePatterns,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        string trigger = "MANUAL")
    {
        var started = DateTimeOffset.Now;
        log.Cleanup($"EXECUTE ({trigger}) start: {reviewed.Items.Count} item(s), est. {ByteSize.FormatGb(reviewed.EstimatedBytes)} | {reviewed.Options}");

        long? before = await TryDfTotal(ct).ConfigureAwait(false);

        progress?.Report("Re-checking current state…");
        var fresh = CleanupPlanner.Plan(await freshInput(ct).ConfigureAwait(false), reviewed.Options, protectedImagePatterns);
        var stillEligible = fresh.Items.ToDictionary(i => (i.Kind, i.Key));

        var outcomes = new List<CleanupOutcome>();
        var n = 0;
        foreach (var item in reviewed.Items)
        {
            ct.ThrowIfCancellationRequested();
            n++;
            progress?.Report($"[{n}/{reviewed.Items.Count}] {item.Display}");

            if (!stillEligible.TryGetValue((item.Kind, item.Key), out var now) || !now.Args.SequenceEqual(item.Args))
            {
                var why = fresh.Protected.FirstOrDefault(p => p.Kind == item.Kind && p.Key == item.Key)?.Reason
                          ?? "no longer present or no longer matches the rules";
                outcomes.Add(Record(item, OutcomeStatus.Skipped, "skipped: " + why));
                continue;
            }

            var timeout = item.Kind == CleanupKind.BuildCache ? TimeSpan.FromMinutes(15) : TimeSpan.FromMinutes(2);
            var r = await docker.RunGuardedAsync(item.Args, timeout, ct).ConfigureAwait(false);
            outcomes.Add(r.Succeeded
                ? Record(item, OutcomeStatus.Removed, BuilderSummary(item, r.StdOut))
                : Record(item, OutcomeStatus.Failed,
                    r.TimedOut ? "timed out" : FirstLine(r.StdErr) is { Length: > 0 } e ? e : $"exit {r.ExitCode}"));
        }

        long? after = await TryDfTotal(ct).ConfigureAwait(false);
        var run = new CleanupRun(started, DateTimeOffset.Now - started, outcomes, before, after);
        log.Cleanup($"EXECUTE ({trigger}) done: {run.Removed} removed, {run.Skipped} skipped, {run.Failed} failed; " +
                    $"docker usage {Fmt(before)} -> {Fmt(after)}, recovered {Fmt(run.RecoveredBytes)} inside the vhdx " +
                    $"(the vhdx file only shrinks with Shrink disk) in {run.Duration.TotalSeconds:0}s");
        return run;
    }

    /// <summary>Writes a dry-run plan to the cleanup log.</summary>
    public static void LogDryRun(AppLog log, CleanupPlan plan)
    {
        log.Cleanup($"DRY RUN: {plan.Items.Count} item(s) would be removed, est. {ByteSize.FormatGb(plan.EstimatedBytes)}; " +
                    $"{plan.Protected.Count} protected | {plan.Options}");
        foreach (var i in plan.Items)
            log.Cleanup($"  DRY RUN would run: {i.Command}  # {i.Display}; {i.Reason}; ~{ByteSize.Format(i.EstimatedBytes)}");
        foreach (var p in plan.Protected)
            log.Cleanup($"  DRY RUN protected {p.Kind}: {p.Display}; {p.Reason}");
    }

    private CleanupOutcome Record(CleanupItem item, OutcomeStatus status, string message)
    {
        var tag = status switch { OutcomeStatus.Removed => "REMOVED", OutcomeStatus.Skipped => "SKIPPED", _ => "FAILED " };
        log.Cleanup($"  {tag} {item.Kind} {item.Display} (~{ByteSize.Format(item.EstimatedBytes)}) | {item.Command} | {message}");
        if (status == OutcomeStatus.Failed) log.Problem("cleanup", $"{item.Command} failed", message);
        return new CleanupOutcome(item, status, message);
    }

    private async Task<long?> TryDfTotal(CancellationToken ct)
    {
        try { return (await docker.GetSystemDfAsync(ct).ConfigureAwait(false)).TotalBytes; }
        catch (DockerQueryException) { return null; }
    }

    private static string BuilderSummary(CleanupItem item, string stdout) =>
        item.Kind == CleanupKind.BuildCache && stdout.Split('\n').LastOrDefault(l => l.Contains("reclaimed", StringComparison.OrdinalIgnoreCase)) is { } l
            ? l.Trim()
            : "ok";

    private static string FirstLine(string s) =>
        s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";

    private static string Fmt(long? b) => b is { } v ? ByteSize.FormatGb(v) : "?";
}
