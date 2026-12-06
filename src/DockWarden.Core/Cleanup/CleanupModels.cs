using DockWarden.Core.Docker;

namespace DockWarden.Core.Cleanup;

/// <summary>What a cleanup may remove. There is deliberately no Volume kind: volumes are never part of a plan.</summary>
public enum CleanupKind { Container, Image, BuildCache }

public sealed class CleanupOptions
{
    public bool RemoveStoppedContainers { get; set; } = true;
    public int StoppedContainerMinDays { get; set; } = 7;
    public bool RemoveDanglingImages { get; set; } = true;
    public bool RemoveOldUnusedImages { get; set; } = false;
    public int UnusedImageMinDays { get; set; } = 30;
    public bool TrimBuildCache { get; set; } = true;
    public double BuildCacheCapGb { get; set; } = 10;

    public CleanupOptions Clone() => (CleanupOptions)MemberwiseClone();

    public override string ToString() =>
        $"stopped containers ≥{StoppedContainerMinDays}d: {On(RemoveStoppedContainers)}, dangling images: {On(RemoveDanglingImages)}, " +
        $"unused images ≥{UnusedImageMinDays}d: {On(RemoveOldUnusedImages)}, build cache cap {BuildCacheCapGb:0.#} GB: {On(TrimBuildCache)}";

    private static string On(bool b) => b ? "on" : "off";
}

/// <summary>One removal, with the exact docker arguments that will run.</summary>
public sealed record CleanupItem(
    CleanupKind Kind,
    string Key,
    string Display,
    long EstimatedBytes,
    string Reason,
    IReadOnlyList<string> Args)
{
    public string Command => "docker " + string.Join(' ', Args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
}

/// <summary>Something that matched a rule but is kept, with the protection that kept it.</summary>
public sealed record ProtectedItem(CleanupKind Kind, string Key, string Display, string Reason);

public sealed record CleanupPlan(
    DateTimeOffset CreatedAt,
    CleanupOptions Options,
    IReadOnlyList<CleanupItem> Items,
    IReadOnlyList<ProtectedItem> Protected)
{
    public long EstimatedBytes => Items.Sum(i => i.EstimatedBytes);
    public int Count(CleanupKind k) => Items.Count(i => i.Kind == k);
}

public sealed record ComposeProjectInfo(
    string Name,
    bool HasRunningContainers,
    IReadOnlyList<string> ConfigFiles,
    bool ConfigFilesExist,
    IReadOnlyList<string> ImageRefs,
    bool ImagesKnown)
{
    /// <summary>"Running or defined": has a running container, or its compose files are still on disk.</summary>
    public bool IsActive => HasRunningContainers || ConfigFilesExist;
}

public sealed record ComposeInfo(IReadOnlyList<ComposeProjectInfo> Projects)
{
    public static readonly ComposeInfo Empty = new([]);

    public ComposeProjectInfo? Get(string? name) =>
        name is null ? null : Projects.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public bool IsActiveProject(string? name) => Get(name)?.IsActive == true;

    /// <summary>Name of an active compose project that defines one of this image's tags, or null.</summary>
    public string? ImageOwner(ImageInfo image)
    {
        var tags = image.Tags.Select(ImageRefs.Normalize).ToList();
        foreach (var p in Projects.Where(p => p.IsActive))
        {
            if (p.ImagesKnown)
            {
                var refs = p.ImageRefs.Select(ImageRefs.Normalize).ToHashSet();
                if (tags.Any(refs.Contains)) return p.Name;
            }
            else
            {
                // `docker compose config` failed: fall back to compose's default build image naming.
                var prefixA = p.Name.ToLowerInvariant() + "-";
                var prefixB = p.Name.ToLowerInvariant() + "_";
                if (tags.Any(t => t.StartsWith(prefixA) || t.StartsWith(prefixB))) return p.Name;
            }
        }
        return null;
    }
}

/// <summary>Everything the planner needs, gathered from docker. The planner itself never calls docker.</summary>
public sealed record CleanupInput(
    DateTimeOffset Now,
    IReadOnlyList<ContainerInfo> Containers,
    IReadOnlyList<ImageInfo> Images,
    IReadOnlySet<string> DanglingImageIds,
    ComposeInfo Compose,
    DiskUsageRow? BuildCache,
    string? BuildCachePruneFlag);

public enum OutcomeStatus { Removed, Skipped, Failed }

public sealed record CleanupOutcome(CleanupItem Item, OutcomeStatus Status, string Message);

public sealed record CleanupRun(
    DateTimeOffset StartedAt,
    TimeSpan Duration,
    IReadOnlyList<CleanupOutcome> Outcomes,
    long? DockerBytesBefore,
    long? DockerBytesAfter)
{
    public long? RecoveredBytes =>
        DockerBytesBefore is { } b && DockerBytesAfter is { } a ? Math.Max(0, b - a) : null;
    public int Removed => Outcomes.Count(o => o.Status == OutcomeStatus.Removed);
    public int Skipped => Outcomes.Count(o => o.Status == OutcomeStatus.Skipped);
    public int Failed => Outcomes.Count(o => o.Status == OutcomeStatus.Failed);
}
