namespace DockWarden.Core.Docker;

public sealed record VolumeInfo(
    string Name,
    string Driver,
    IReadOnlyDictionary<string, string> Labels,
    int Links,
    long SizeBytes)
{
    public bool IsAnonymous => Labels.ContainsKey("com.docker.volume.anonymous");
    public string? ComposeProject => Labels.GetValueOrDefault(ContainerInfo.ComposeProjectLabel);

    /// <summary>Who created it, as far as labels say.</summary>
    public string Origin =>
        ComposeProject is { } p ? $"compose: {p}" :
        Labels.ContainsKey("com.gitlab.gitlab-runner.managed") ? "gitlab-runner " + Labels.GetValueOrDefault("com.gitlab.gitlab-runner.type", "") :
        IsAnonymous ? "anonymous" :
        "named";
}
