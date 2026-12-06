using DockWarden.Core.Docker;
using DockWarden.Core.Logging;

namespace DockWarden.Core.Cleanup;

/// <summary>Gathers a fresh <see cref="CleanupInput"/> from docker (read-only calls only).</summary>
public sealed class CleanupInputBuilder(DockerCli docker, AppLog log)
{
    public async Task<CleanupInput> BuildAsync(IReadOnlyList<string> extraComposeFiles, CancellationToken ct = default)
    {
        var containersTask = docker.GetContainersAsync(ct);
        var imagesTask = docker.GetImagesAsync(ct);
        var danglingTask = docker.GetDanglingImageIdsAsync(ct);
        var dfTask = docker.GetSystemDfAsync(ct);
        var flagTask = docker.GetBuilderPruneFlagAsync(ct);
        await Task.WhenAll(containersTask, imagesTask, danglingTask, dfTask, flagTask).ConfigureAwait(false);

        var containers = containersTask.Result;
        var compose = await DiscoverComposeAsync(containers, extraComposeFiles, ct).ConfigureAwait(false);
        return new CleanupInput(
            DateTimeOffset.Now,
            containers,
            imagesTask.Result,
            danglingTask.Result,
            compose,
            dfTask.Result.Get("Build Cache"),
            flagTask.Result);
    }

    /// <summary>
    /// Compose projects come from container labels (com.docker.compose.project + config_files) and from
    /// compose files listed in Settings, so projects with no containers yet are still protected.
    /// </summary>
    public async Task<ComposeInfo> DiscoverComposeAsync(IReadOnlyList<ContainerInfo> containers, IReadOnlyList<string> extraFiles, CancellationToken ct)
    {
        var projects = new List<ComposeProjectInfo>();
        foreach (var g in containers.Where(c => c.ComposeProject is not null)
                     .GroupBy(c => c.ComposeProject!, StringComparer.OrdinalIgnoreCase))
        {
            var files = g.Select(c => c.Labels.GetValueOrDefault(ContainerInfo.ComposeConfigFilesLabel, ""))
                .SelectMany(s => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var exist = files.Count > 0 && files.All(File.Exists);
            IReadOnlyList<string>? images = null;
            if (exist)
            {
                images = await docker.GetComposeImagesAsync(g.Key, files, ct).ConfigureAwait(false);
                if (images is null)
                    log.Problem("compose", $"Could not read images of compose project '{g.Key}'; protecting '{g.Key}-*' images instead",
                        string.Join(", ", files));
            }
            projects.Add(new ComposeProjectInfo(g.Key, g.Any(c => c.IsRunning), files, exist, images ?? [], images is not null));
        }

        foreach (var file in extraFiles.Where(f => !string.IsNullOrWhiteSpace(f)))
        {
            var exists = File.Exists(file);
            IReadOnlyList<string>? images = exists ? await docker.GetComposeImagesAsync(null, [file], ct).ConfigureAwait(false) : null;
            if (!exists) log.Problem("compose", "Compose file from Settings not found", file);
            else if (images is null) log.Problem("compose", "Could not read images from compose file in Settings", file);
            projects.Add(new ComposeProjectInfo("file:" + file, false, [file], exists, images ?? [], images is not null));
        }
        return new ComposeInfo(projects);
    }
}
