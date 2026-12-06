using DockWarden.Core.Process;

namespace DockWarden.Tests;

/// <summary>Recorded / representative docker CLI output used by the tests.</summary>
internal static class Fixtures
{
    public const string SystemDf = """
        {"Active":"6","Reclaimable":"18.42GB (61%)","Size":"30.1GB","TotalCount":"41","Type":"Images"}
        {"Active":"3","Reclaimable":"1.2MB (0%)","Size":"512.4MB","TotalCount":"9","Type":"Containers"}
        {"Active":"2","Reclaimable":"3.1GB (37%)","Size":"8.4GB","TotalCount":"7","Type":"Local Volumes"}
        {"Active":"0","Reclaimable":"22.75GB","Size":"24.9GB","TotalCount":"611","Type":"Build Cache"}
        """;

    public const string ImageLs = """
        {"Containers":"N/A","CreatedAt":"2026-11-30 09:12:44 +0200 SAST","CreatedSince":"6 days ago","Digest":"\u003cnone\u003e","ID":"sha256:aaaaaaaaaaaa1111111111111111111111111111111111111111111111111111","Repository":"zola/api","SharedSize":"N/A","Size":"1.84GB","Tag":"latest","UniqueSize":"N/A","VirtualSize":"1.84GB"}
        {"Containers":"N/A","CreatedAt":"2026-11-30 09:12:44 +0200 SAST","CreatedSince":"6 days ago","Digest":"\u003cnone\u003e","ID":"sha256:aaaaaaaaaaaa1111111111111111111111111111111111111111111111111111","Repository":"zola/api","SharedSize":"N/A","Size":"1.84GB","Tag":"build-412","UniqueSize":"N/A","VirtualSize":"1.84GB"}
        {"Containers":"N/A","CreatedAt":"2026-10-02 17:01:09 +0200 SAST","CreatedSince":"2 months ago","Digest":"\u003cnone\u003e","ID":"sha256:bbbbbbbbbbbb2222222222222222222222222222222222222222222222222222","Repository":"\u003cnone\u003e","SharedSize":"N/A","Size":"912MB","Tag":"\u003cnone\u003e","UniqueSize":"N/A","VirtualSize":"912MB"}
        {"Containers":"N/A","CreatedAt":"2026-09-14 08:00:00 -0500 CDT","CreatedSince":"3 months ago","Digest":"\u003cnone\u003e","ID":"sha256:cccccccccccc3333333333333333333333333333333333333333333333333333","Repository":"postgres","SharedSize":"N/A","Size":"438MB","Tag":"16","UniqueSize":"N/A","VirtualSize":"438MB"}
        """;

    public const string ContainerInspect = """
        [
          {
            "Id": "1111111111111111111111111111111111111111111111111111111111111111",
            "Created": "2026-11-01T08:00:00.123456789Z",
            "State": { "Status": "running", "Running": true, "StartedAt": "2026-12-06T07:00:00.5Z", "FinishedAt": "0001-01-01T00:00:00Z" },
            "Image": "sha256:cccccccccccc3333333333333333333333333333333333333333333333333333",
            "Name": "/zola-db-1",
            "Config": { "Image": "postgres:16", "Labels": { "com.docker.compose.project": "zola", "com.docker.compose.service": "db", "com.docker.compose.project.config_files": "C:\\src\\zola\\compose.yaml" } }
          },
          {
            "Id": "2222222222222222222222222222222222222222222222222222222222222222",
            "Created": "2026-11-20T10:00:00Z",
            "State": { "Status": "exited", "Running": false, "FinishedAt": "2026-11-26T12:30:00.987654321Z" },
            "Image": "sha256:aaaaaaaaaaaa1111111111111111111111111111111111111111111111111111",
            "Name": "/old-api-test",
            "Config": { "Image": "zola/api:latest", "Labels": null }
          },
          {
            "Id": "3333333333333333333333333333333333333333333333333333333333333333",
            "Created": "2026-12-01T10:00:00Z",
            "State": { "Status": "created", "Running": false, "FinishedAt": "0001-01-01T00:00:00Z" },
            "Image": "sha256:bbbbbbbbbbbb2222222222222222222222222222222222222222222222222222",
            "Name": "/never-started",
            "Config": { "Image": "sha256:bbbbbbbbbbbb", "Labels": {} }
          }
        ]
        """;

    /// <summary>Exactly what `docker version` printed on this machine with Docker Desktop stopped.</summary>
    public const string PipeMissingError =
        "failed to connect to the docker API at npipe:////./pipe/dockerDesktopLinuxEngine; check if the path is correct and if the daemon is running: open //./pipe/dockerDesktopLinuxEngine: The system cannot find the file specified.";
}

/// <summary>Returns canned results keyed by the joined argument list prefix.</summary>
internal sealed class FakeRunner : ICommandRunner
{
    private readonly List<(string Prefix, CommandResult Result)> _responses = [];
    public List<string> Calls { get; } = [];

    public FakeRunner On(string argsPrefix, CommandResult result)
    {
        _responses.Add((argsPrefix, result));
        return this;
    }

    public Task<CommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct = default)
    {
        var joined = string.Join(' ', arguments);
        Calls.Add(joined);
        foreach (var (prefix, result) in _responses)
            if (joined.StartsWith(prefix, StringComparison.Ordinal)) return Task.FromResult(result);
        return Task.FromResult(CommandResult.Fail(1, $"no fake for: {joined}"));
    }
}
