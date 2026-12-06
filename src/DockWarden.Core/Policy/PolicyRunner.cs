using DockWarden.Core.Cleanup;
using DockWarden.Core.Docker;
using DockWarden.Core.Logging;
using DockWarden.Core.Util;

namespace DockWarden.Core.Policy;

public enum PolicyOutcomeKind { Ran, NothingToDo, Skipped, Failed }

public sealed record PolicyOutcome(PolicyOutcomeKind Kind, string Message, CleanupRun? Run = null);

/// <summary>
/// One scheduled run: same planner, same protections, same re-check and command guard as a manual cleanup.
/// Only containers, images and build cache. Never volumes, never shrink (that one always asks).
/// </summary>
public sealed class PolicyRunner(DockerCli docker, CleanupInputBuilder builder, CleanupExecutor executor, AppLog log)
{
    public async Task<PolicyOutcome> RunAsync(
        PolicySettings policy,
        IReadOnlyList<string> protectedImages,
        IReadOnlyList<string> extraComposeFiles,
        CancellationToken ct = default)
    {
        var engine = await docker.GetEngineStatusAsync(ct).ConfigureAwait(false);
        if (!engine.IsUsable)
        {
            var msg = $"Scheduled cleanup skipped: engine {engine.Label.ToLowerInvariant()}. Will retry.";
            log.Cleanup("POLICY " + msg);
            return new(PolicyOutcomeKind.Skipped, msg);
        }

        try
        {
            var input = await builder.BuildAsync(extraComposeFiles, ct).ConfigureAwait(false);
            var plan = CleanupPlanner.Plan(input, policy.Rules, protectedImages);
            log.Cleanup($"POLICY run ({policy.Describe()}): {plan.Items.Count} item(s) selected, {plan.Protected.Count} protected");
            if (plan.Items.Count == 0)
                return new(PolicyOutcomeKind.NothingToDo, "Scheduled cleanup: nothing matched the rules.");

            var run = await executor.ExecuteAsync(plan, c => builder.BuildAsync(extraComposeFiles, c), protectedImages, null, ct, trigger: "POLICY")
                .ConfigureAwait(false);
            var recovered = run.RecoveredBytes is { } r ? ByteSize.FormatGb(r) : "?";
            return new(run.Failed > 0 ? PolicyOutcomeKind.Failed : PolicyOutcomeKind.Ran,
                $"Scheduled cleanup: {run.Removed} removed, {run.Skipped} skipped, {run.Failed} failed; recovered {recovered} inside the vhdx.", run);
        }
        catch (Exception ex) when (ex is DockerQueryException or InvalidOperationException or System.Text.Json.JsonException)
        {
            log.Problem("policy", "Scheduled cleanup failed", ex.Message);
            return new(PolicyOutcomeKind.Failed, "Scheduled cleanup failed: " + ex.Message);
        }
    }
}
