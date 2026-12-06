using DockWarden.Core.Docker;
using DockWarden.Core.Logging;
using DockWarden.Core.Util;

namespace DockWarden.Core.Cleanup;

public enum VolumeVerdict { Removable, InUse, Protected }

public sealed record VolumeRow(VolumeInfo Volume, VolumeVerdict Verdict, string Reason, bool Warn);

/// <summary>
/// Volumes are only removed from the manual dialog, one ticked row at a time, after a confirmation that names
/// every volume. Nothing selects them automatically; rows start unticked; in-use and allow-listed rows cannot be ticked.
/// </summary>
public static class VolumeReview
{
    public static IReadOnlyList<VolumeRow> Review(
        IReadOnlyList<VolumeInfo> volumes,
        IReadOnlyList<ContainerInfo> containers,
        IReadOnlyList<string> protectedVolumePatterns,
        ComposeInfo compose)
    {
        var mountedBy = containers
            .SelectMany(c => c.Volumes.Select(v => (Volume: v, Container: c)))
            .GroupBy(x => x.Volume, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Container).ToList(), StringComparer.Ordinal);

        var rows = new List<VolumeRow>();
        foreach (var v in volumes)
        {
            if (mountedBy.TryGetValue(v.Name, out var users))
            {
                var running = users.FirstOrDefault(u => u.IsRunning);
                rows.Add(new(v, VolumeVerdict.InUse,
                    running is not null ? $"mounted by running container {running.Name}" : $"mounted by stopped container {users[0].Name}", false));
            }
            else if (v.Links > 0)
                rows.Add(new(v, VolumeVerdict.InUse, $"docker reports {v.Links} container link(s)", false));
            else if (Glob.FirstMatch(protectedVolumePatterns, [v.Name]) is { } pat)
                rows.Add(new(v, VolumeVerdict.Protected, $"matches allow-list '{pat}'", false));
            else if (v.ComposeProject is { } p && compose.IsActiveProject(p))
                rows.Add(new(v, VolumeVerdict.Removable, $"compose project '{p}' is defined: this may be its data", Warn: true));
            else if (!v.IsAnonymous)
                rows.Add(new(v, VolumeVerdict.Removable, "named volume, not mounted: may hold data", Warn: true));
            else
                rows.Add(new(v, VolumeVerdict.Removable, "anonymous volume, not mounted", false));
        }
        return rows.OrderByDescending(r => r.Volume.SizeBytes).ToList();
    }
}

public sealed record VolumeOutcome(string Name, OutcomeStatus Status, string Message, long SizeBytes);

public sealed class VolumeRemover(DockerCli docker, AppLog log)
{
    /// <summary>Removes the given volumes, re-checking each one first. No --force.</summary>
    public async Task<IReadOnlyList<VolumeOutcome>> RemoveAsync(
        IReadOnlyList<VolumeInfo> selected,
        IReadOnlyList<string> protectedVolumePatterns,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        log.Cleanup($"VOLUMES start: {selected.Count} volume(s) confirmed by the user, {ByteSize.FormatGb(selected.Sum(v => v.SizeBytes))}");
        var outcomes = new List<VolumeOutcome>();
        foreach (var v in selected)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report("Removing volume " + v.Name);
            VolumeOutcome outcome;
            if (Glob.FirstMatch(protectedVolumePatterns, [v.Name]) is { } pat)
                outcome = new(v.Name, OutcomeStatus.Skipped, $"skipped: matches allow-list '{pat}'", v.SizeBytes);
            else if ((await docker.GetContainersUsingVolumeAsync(v.Name, ct).ConfigureAwait(false)).Count > 0)
                outcome = new(v.Name, OutcomeStatus.Skipped, "skipped: a container now uses it", v.SizeBytes);
            else
            {
                var r = await docker.RunGuardedAsync(["volume", "rm", v.Name], TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
                outcome = r.Succeeded
                    ? new(v.Name, OutcomeStatus.Removed, "removed", v.SizeBytes)
                    : new(v.Name, OutcomeStatus.Failed, r.TimedOut ? "timed out" : r.StdErr.Trim(), v.SizeBytes);
                if (!r.Succeeded) log.Problem("cleanup", $"docker volume rm {v.Name} failed", outcome.Message);
            }
            log.Cleanup($"  VOLUME {outcome.Status.ToString().ToUpperInvariant()} {v.Name} ({ByteSize.Format(v.SizeBytes)}, {v.Origin}) | {outcome.Message}");
            outcomes.Add(outcome);
        }
        var freed = outcomes.Where(o => o.Status == OutcomeStatus.Removed).Sum(o => o.SizeBytes);
        log.Cleanup($"VOLUMES done: {outcomes.Count(o => o.Status == OutcomeStatus.Removed)} removed, ~{ByteSize.FormatGb(freed)} freed inside the vhdx");
        return outcomes;
    }
}
