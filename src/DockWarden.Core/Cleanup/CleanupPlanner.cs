using DockWarden.Core.Docker;
using DockWarden.Core.Util;

namespace DockWarden.Core.Cleanup;

/// <summary>
/// Pure function: (docker state, options, allow-list) → removal plan. The dry run shows this plan;
/// the executor runs exactly this plan after re-planning against fresh state.
///
/// Rules, in the order they are checked:
///   Containers  running → never considered.
///               stopped < N days → not selected.
///               belongs to an active compose project (running, or compose file still on disk) → protected.
///               image matches the allow-list → protected.
///   Images      only dangling images (if enabled) or tagged images older than N days (if enabled).
///               used by any container that is not itself being removed → protected (running or stopped).
///               tag defined by an active compose project → protected.
///               tag matches the allow-list → protected.
///   Build cache trimmed to the cap with `builder prune`, which only ever removes cache not in use.
///   Volumes     never. They have no CleanupKind.
/// </summary>
public static class CleanupPlanner
{
    public static CleanupPlan Plan(CleanupInput input, CleanupOptions o, IReadOnlyList<string> protectedImagePatterns)
    {
        var items = new List<CleanupItem>();
        var kept = new List<ProtectedItem>();
        var imagesById = input.Images.GroupBy(i => i.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        // ---- Containers ---------------------------------------------------------------
        var removing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in input.Containers.Where(c => !c.IsRunning))
        {
            if (!o.RemoveStoppedContainers) break;
            var stopped = c.StoppedFor(input.Now) ?? TimeSpan.Zero;
            if (stopped < TimeSpan.FromDays(o.StoppedContainerMinDays)) continue;

            var display = $"{c.Name} ({c.ImageRef})";
            string? why = null;
            if (c.ComposeProject is { } proj && input.Compose.IsActiveProject(proj))
            {
                var p = input.Compose.Get(proj)!;
                why = $"compose project '{proj}' is {(p.HasRunningContainers ? "running" : "defined on disk")}";
            }
            else
            {
                var tags = imagesById.TryGetValue(c.ImageId, out var img) ? img.Tags : [];
                if (Glob.FirstMatch(protectedImagePatterns, ImageRefs.MatchCandidates(tags.Append(c.ImageRef))) is { } pat)
                    why = $"image matches allow-list '{pat}'";
            }

            if (why is not null)
            {
                kept.Add(new ProtectedItem(CleanupKind.Container, c.Id, display, why));
                continue;
            }
            removing.Add(c.Id);
            items.Add(new CleanupItem(CleanupKind.Container, c.Id, display, 0,
                $"stopped {Days(stopped)} (≥ {o.StoppedContainerMinDays} days)",
                ["container", "rm", c.Id]));
        }

        // ---- Images -------------------------------------------------------------------
        var remainingUsers = input.Containers
            .Where(c => !removing.Contains(c.Id))
            .GroupBy(c => c.ImageId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        foreach (var img in imagesById.Values)
        {
            var dangling = o.RemoveDanglingImages && input.DanglingImageIds.Contains(img.Id);
            var age = img.Created is { } created ? input.Now - created : (TimeSpan?)null;
            var old = o.RemoveOldUnusedImages && !img.IsDangling && age >= TimeSpan.FromDays(o.UnusedImageMinDays);
            if (!dangling && !old) continue;

            string? why = null;
            if (remainingUsers.TryGetValue(img.Id, out var users))
            {
                var running = users.FirstOrDefault(u => u.IsRunning);
                why = running is not null
                    ? $"used by running container {running.Name}"
                    : $"used by stopped container {users[0].Name}" + (users[0].ComposeProject is { } cp ? $" (compose '{cp}')" : "");
            }
            else if (input.Compose.ImageOwner(img) is { } owner)
                why = $"defined by compose project '{owner}'";
            else if (Glob.FirstMatch(protectedImagePatterns, ImageRefs.MatchCandidates(img.Tags)) is { } pat)
                why = $"matches allow-list '{pat}'";

            if (why is not null)
            {
                kept.Add(new ProtectedItem(CleanupKind.Image, img.Id, img.DisplayName, why));
                continue;
            }

            // Tagged images are removed by tag (all of them), so `image rm` works without --force.
            string[] args = img.IsDangling ? ["image", "rm", img.Id] : ["image", "rm", .. img.Tags];
            var reason = dangling ? "dangling (untagged)" : $"unused, created {Days(age!.Value)} ago (≥ {o.UnusedImageMinDays} days)";
            items.Add(new CleanupItem(CleanupKind.Image, img.Id, img.DisplayName, img.SizeBytes, reason, args));
        }

        // ---- Build cache --------------------------------------------------------------
        if (o.TrimBuildCache && input.BuildCache is { } cache)
        {
            var cap = ByteSize.FromGb(o.BuildCacheCapGb);
            if (input.BuildCachePruneFlag is null)
                kept.Add(new ProtectedItem(CleanupKind.BuildCache, "build-cache", "Build cache",
                    "this docker version has neither --max-used-space nor --keep-storage"));
            else if (cache.SizeBytes <= cap)
                kept.Add(new ProtectedItem(CleanupKind.BuildCache, "build-cache", "Build cache",
                    $"{ByteSize.FormatGb(cache.SizeBytes)} is already under the {o.BuildCacheCapGb:0.#} GB cap"));
            else
            {
                var estimate = Math.Min(cache.ReclaimableBytes, cache.SizeBytes - cap);
                items.Add(new CleanupItem(CleanupKind.BuildCache, "build-cache",
                    $"Build cache {ByteSize.FormatGb(cache.SizeBytes)} → cap {o.BuildCacheCapGb:0.#} GB",
                    estimate,
                    $"over the cap; only cache not in use is pruned (reclaimable now: {ByteSize.FormatGb(cache.ReclaimableBytes)})",
                    ["builder", "prune", "-f", input.BuildCachePruneFlag, cap.ToString(System.Globalization.CultureInfo.InvariantCulture)]));
            }
        }

        return new CleanupPlan(input.Now, o.Clone(), items, kept);
    }

    private static string Days(TimeSpan t) => t.TotalDays >= 1 ? $"{Math.Floor(t.TotalDays):0} days" : $"{t.TotalHours:0} h";
}
