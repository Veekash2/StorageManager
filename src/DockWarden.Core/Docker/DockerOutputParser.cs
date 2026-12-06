using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DockWarden.Core.Process;
using DockWarden.Core.Util;

namespace DockWarden.Core.Docker;

/// <summary>Pure functions that turn docker CLI output into models. All unit-tested with recorded output.</summary>
public static partial class DockerOutputParser
{
    private static readonly string[] EngineDownMarkers =
    [
        "dockerDesktopLinuxEngine",
        "cannot find the file specified",
        "failed to connect to the docker API",
        "Is the docker daemon running",
        "error during connect",
        "open //./pipe/docker_engine",
    ];

    public static EngineStatus ClassifyEngine(CommandResult r, bool dockerDesktopProcessRunning)
    {
        if (r.ExecutableNotFound)
            return new(EngineState.CliMissing, null, r.StdErr);
        if (r.TimedOut)
            return new(EngineState.NotResponding, null, "`docker version` did not answer before the timeout");

        var version = r.StdOut.Trim();
        if (r.ExitCode == 0 && version.Length > 0)
            return new(EngineState.Running, version, "Engine answered");

        var err = FirstLine(r.StdErr);
        if (EngineDownMarkers.Any(m => r.StdErr.Contains(m, StringComparison.OrdinalIgnoreCase)))
        {
            return dockerDesktopProcessRunning
                ? new(EngineState.Starting, null, "Docker Desktop is running but the engine pipe is not up: " + err)
                : new(EngineState.NotRunning, null, "Docker Desktop is not running");
        }
        return new(EngineState.Error, null, err.Length > 0 ? err : $"docker version exit code {r.ExitCode}");
    }

    /// <summary>Parses `docker system df --format "{{json .}}"` (one JSON object per line).</summary>
    public static DiskUsageSummary ParseSystemDf(string stdout)
    {
        var rows = new List<DiskUsageRow>();
        foreach (var obj in JsonLines(stdout))
        {
            rows.Add(new DiskUsageRow(
                Category: Str(obj, "Type"),
                TotalCount: Int(Str(obj, "TotalCount")),
                ActiveCount: Int(Str(obj, "Active")),
                SizeBytes: ByteSize.ParseOrZero(Str(obj, "Size")),
                ReclaimableBytes: ByteSize.ParseOrZero(Str(obj, "Reclaimable"))));
        }
        return new DiskUsageSummary(rows);
    }

    /// <summary>
    /// Parses `docker image ls -a --no-trunc --format "{{json .}}"`. One image ID can appear once per tag;
    /// rows are merged by ID so sizes are not double counted.
    /// </summary>
    public static IReadOnlyList<ImageInfo> ParseImages(string stdout)
    {
        var byId = new Dictionary<string, (List<string> Tags, long Size, DateTimeOffset? Created)>();
        var order = new List<string>();
        foreach (var obj in JsonLines(stdout))
        {
            var id = Str(obj, "ID");
            if (id.Length == 0) continue;
            var repo = Str(obj, "Repository");
            var tag = Str(obj, "Tag");
            if (!byId.TryGetValue(id, out var entry))
            {
                entry = ([], ByteSize.ParseOrZero(Str(obj, "Size")), ParseDockerTimestamp(Str(obj, "CreatedAt")));
                byId[id] = entry;
                order.Add(id);
            }
            if (repo is not ("" or "<none>"))
            {
                var name = tag is "" or "<none>" ? repo : $"{repo}:{tag}";
                if (!entry.Tags.Contains(name)) entry.Tags.Add(name);
            }
        }
        return order.Select(id => new ImageInfo(id, byId[id].Tags, byId[id].Size, byId[id].Created)).ToList();
    }

    /// <summary>Parses the JSON array from `docker container inspect id...`.</summary>
    public static IReadOnlyList<ContainerInfo> ParseContainerInspect(string stdout)
    {
        var list = new List<ContainerInfo>();
        if (string.IsNullOrWhiteSpace(stdout)) return list;
        using var doc = JsonDocument.Parse(stdout);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

        foreach (var c in doc.RootElement.EnumerateArray())
        {
            var state = c.TryGetProperty("State", out var s) ? s : default;
            var config = c.TryGetProperty("Config", out var cfg) ? cfg : default;

            var labels = new Dictionary<string, string>();
            if (config.ValueKind == JsonValueKind.Object &&
                config.TryGetProperty("Labels", out var lbl) && lbl.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in lbl.EnumerateObject())
                    labels[p.Name] = p.Value.GetString() ?? "";
            }

            var volumes = new List<string>();
            if (c.TryGetProperty("Mounts", out var mounts) && mounts.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in mounts.EnumerateArray())
                    if (Str(m, "Type") == "volume" && Str(m, "Name") is { Length: > 0 } vn)
                        volumes.Add(vn);
            }

            list.Add(new ContainerInfo(
                Id: Str(c, "Id"),
                Name: Str(c, "Name").TrimStart('/'),
                ImageId: Str(c, "Image"),
                ImageRef: config.ValueKind == JsonValueKind.Object ? Str(config, "Image") : "",
                Status: state.ValueKind == JsonValueKind.Object ? Str(state, "Status") : "unknown",
                IsRunning: state.ValueKind == JsonValueKind.Object &&
                           state.TryGetProperty("Running", out var run) && run.ValueKind == JsonValueKind.True,
                Created: ParseIso(Str(c, "Created")) ?? DateTimeOffset.MinValue,
                FinishedAt: state.ValueKind == JsonValueKind.Object ? ParseIso(Str(state, "FinishedAt")) : null,
                Labels: labels,
                VolumeNames: volumes));
        }
        return list;
    }

    /// <summary>Parses the "Volumes" array of `docker system df -v --format json`.</summary>
    public static IReadOnlyList<VolumeInfo> ParseVolumesFromDfVerbose(string stdout)
    {
        var list = new List<VolumeInfo>();
        if (string.IsNullOrWhiteSpace(stdout)) return list;
        using var doc = JsonDocument.Parse(stdout.Trim());
        if (!doc.RootElement.TryGetProperty("Volumes", out var vols) || vols.ValueKind != JsonValueKind.Array) return list;
        foreach (var v in vols.EnumerateArray())
        {
            list.Add(new VolumeInfo(
                Name: Str(v, "Name"),
                Driver: Str(v, "Driver"),
                Labels: ParseLabelString(Str(v, "Labels")),
                Links: Int(Str(v, "Links")),
                SizeBytes: ByteSize.ParseOrZero(Str(v, "Size"))));
        }
        return list;
    }

    [GeneratedRegex(@",(?=[\w.\-/]+=)")]
    private static partial Regex LabelSeparator();

    /// <summary>"a=1,b=x,y,c=" → {a:1, b:"x,y", c:""}. Commas inside values survive unless followed by "key=".</summary>
    public static IReadOnlyDictionary<string, string> ParseLabelString(string text)
    {
        var d = new Dictionary<string, string>();
        if (string.IsNullOrWhiteSpace(text) || text == "N/A") return d;
        foreach (var part in LabelSeparator().Split(text))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            d[part[..eq]] = part[(eq + 1)..];
        }
        return d;
    }

    [GeneratedRegex(@"^(?<dt>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\s+(?<off>[+-]\d{4})", RegexOptions.CultureInvariant)]
    private static partial Regex DockerTimestamp();

    /// <summary>Parses docker's "2025-11-03 10:20:33 +0200 SAST" format.</summary>
    public static DateTimeOffset? ParseDockerTimestamp(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = DockerTimestamp().Match(text);
        if (!m.Success) return ParseIso(text);
        var off = m.Groups["off"].Value;
        var offset = new TimeSpan(int.Parse(off.Substring(1, 2), CultureInfo.InvariantCulture),
                                  int.Parse(off.Substring(3, 2), CultureInfo.InvariantCulture), 0);
        if (off[0] == '-') offset = -offset;
        var dt = DateTime.ParseExact(m.Groups["dt"].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        return new DateTimeOffset(dt, offset);
    }

    /// <summary>ISO-8601 with nanoseconds; docker's zero time (year 1) means "never" and returns null.</summary>
    public static DateTimeOffset? ParseIso(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        // .NET accepts at most 7 fractional digits; docker writes 9.
        var trimmed = FractionTooLong().Replace(text, m => m.Value[..8]);
        if (!DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var v))
            return null;
        return v.Year <= 1 ? null : v;
    }

    [GeneratedRegex(@"\.\d{8,}")]
    private static partial Regex FractionTooLong();

    public static IEnumerable<JsonElement> JsonLines(string stdout)
    {
        foreach (var raw in stdout.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] != '{') continue;
            JsonElement element;
            try
            {
                using var doc = JsonDocument.Parse(line);
                element = doc.RootElement.Clone();
            }
            catch (JsonException) { continue; }
            yield return element;
        }
    }

    private static string Str(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString() ?? "",
                JsonValueKind.Number => v.GetRawText(),
                _ => "",
            }
            : "";

    private static int Int(string s) =>
        int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static string FirstLine(string s) =>
        s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
}
