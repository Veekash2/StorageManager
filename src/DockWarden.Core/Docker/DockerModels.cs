namespace DockWarden.Core.Docker;

public enum EngineState
{
    Unknown,
    Running,
    /// <summary>Docker Desktop process is up but the engine pipe is not answering yet (or is stuck).</summary>
    Starting,
    /// <summary>Docker Desktop is not running.</summary>
    NotRunning,
    /// <summary>`docker version` timed out: the classic hang that needs a repair.</summary>
    NotResponding,
    CliMissing,
    Error,
}

public sealed record EngineStatus(EngineState State, string? ServerVersion, string Detail)
{
    public bool IsUsable => State == EngineState.Running;

    public string Label => State switch
    {
        EngineState.Running => $"Running {ServerVersion}".Trim(),
        EngineState.Starting => "Starting / pipe not up",
        EngineState.NotRunning => "Not running",
        EngineState.NotResponding => "Not responding",
        EngineState.CliMissing => "docker CLI not found",
        EngineState.Error => "Error",
        _ => "Unknown",
    };
}

/// <summary>One row of `docker system df`.</summary>
public sealed record DiskUsageRow(
    string Category,
    int TotalCount,
    int ActiveCount,
    long SizeBytes,
    long ReclaimableBytes);

public sealed record DiskUsageSummary(IReadOnlyList<DiskUsageRow> Rows)
{
    public long TotalBytes => Rows.Sum(r => r.SizeBytes);
    public long ReclaimableBytes => Rows.Sum(r => r.ReclaimableBytes);

    public DiskUsageRow? Get(string category) =>
        Rows.FirstOrDefault(r => r.Category.Equals(category, StringComparison.OrdinalIgnoreCase));
}

public sealed record ImageInfo(
    string Id,
    IReadOnlyList<string> Tags,
    long SizeBytes,
    DateTimeOffset? Created)
{
    public bool IsDangling => Tags.Count == 0;
    public string DisplayName => Tags.Count == 0 ? "<none>:<none>" : string.Join(", ", Tags);
    public string ShortId => ShortenId(Id);

    internal static string ShortenId(string id)
    {
        var raw = id.StartsWith("sha256:", StringComparison.Ordinal) ? id[7..] : id;
        return raw.Length > 12 ? raw[..12] : raw;
    }
}

public sealed record ContainerInfo(
    string Id,
    string Name,
    string ImageId,
    string ImageRef,
    string Status,
    bool IsRunning,
    DateTimeOffset Created,
    DateTimeOffset? FinishedAt,
    IReadOnlyDictionary<string, string> Labels,
    IReadOnlyList<string>? VolumeNames = null)
{
    /// <summary>Named/anonymous docker volumes mounted by this container (bind mounts excluded).</summary>
    public IReadOnlyList<string> Volumes => VolumeNames ?? [];

    public const string ComposeProjectLabel = "com.docker.compose.project";
    public const string ComposeServiceLabel = "com.docker.compose.service";
    public const string ComposeConfigFilesLabel = "com.docker.compose.project.config_files";

    public string? ComposeProject => Labels.GetValueOrDefault(ComposeProjectLabel);
    public string? ComposeService => Labels.GetValueOrDefault(ComposeServiceLabel);
    public string ShortId => ImageInfo.ShortenId(Id);

    /// <summary>How long a stopped container has been stopped (from FinishedAt, or Created if it never ran).</summary>
    public TimeSpan? StoppedFor(DateTimeOffset now) =>
        IsRunning ? null : now - (FinishedAt ?? Created);
}
