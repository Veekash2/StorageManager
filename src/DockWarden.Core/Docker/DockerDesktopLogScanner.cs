using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DockWarden.Core.Docker;

public sealed record DesktopLogFinding(
    DateTimeOffset Time,
    string File,
    string Component,
    string Message,
    int Count);

/// <summary>
/// Pulls error-looking lines out of Docker Desktop's own host logs (%LOCALAPPDATA%\Docker\log\host).
/// Lines look like: [2026-12-06T10:07:25.002405200Z][com.docker.backend.exe.ipc] message
/// It only reads the tail of recently written files and groups repeats, so it is cheap to run on every refresh.
/// This is a heuristic filter, not Docker's own error classification.
/// </summary>
public static partial class DockerDesktopLogScanner
{
    private const int TailBytes = 256 * 1024;

    [GeneratedRegex(@"^\[(?<ts>\d{4}-\d{2}-\d{2}T[^\]]+)\]\[(?<comp>[^\]]+)\]\s*(?<msg>.*)$")]
    private static partial Regex LinePattern();

    [GeneratedRegex(@"(?i)(level=(error|fatal)|\berror\b|\bfailed\b|\bfatal\b|\bpanic\b|timed out|\btimeout\b|unable to|cannot |eventErrorDialog|exit status [1-9])")]
    private static partial Regex ErrorPattern();

    // Noise: IPC chatter about the error-report API itself, analytics, and JSON payloads with empty Error fields.
    [GeneratedRegex(@"(?i)(ErrorReportAPI|actionErrorLoaded|""Error"":""""|errors?=0\b|error=<nil>|err=<nil>|\bno error\b|clearing any previous)")]
    private static partial Regex NoisePattern();

    // Normalise volatile parts (ids, hex, durations, numbers) so repeats group together.
    [GeneratedRegex(@"\b[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}\b|\b[0-9a-f]{8,}\b|\(\d+(\.\d+)?m?s\)|\b\d+\b", RegexOptions.IgnoreCase)]
    private static partial Regex Volatile();

    public static IReadOnlyList<DesktopLogFinding> Scan(string logDir, DateTimeOffset since, int max = 200)
    {
        if (!Directory.Exists(logDir)) return [];
        var files = new DirectoryInfo(logDir).EnumerateFiles("*.log")
            .Where(f => f.LastWriteTimeUtc >= since.UtcDateTime)
            .ToList();
        var lines = new List<(string File, string Line)>();
        foreach (var f in files)
            foreach (var l in ReadTail(f.FullName, TailBytes))
                lines.Add((f.Name, l));
        return Filter(lines, since, max);
    }

    /// <summary>Pure part of the scan, unit-tested with sample lines.</summary>
    public static IReadOnlyList<DesktopLogFinding> Filter(IEnumerable<(string File, string Line)> lines, DateTimeOffset since, int max = 200)
    {
        var groups = new Dictionary<string, DesktopLogFinding>();
        foreach (var (file, line) in lines)
        {
            var m = LinePattern().Match(line);
            if (!m.Success) continue;
            var msg = m.Groups["msg"].Value;
            if (!ErrorPattern().IsMatch(msg) || NoisePattern().IsMatch(msg)) continue;
            if (!DateTimeOffset.TryParse(TrimFraction(m.Groups["ts"].Value), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var ts) || ts < since) continue;

            var comp = m.Groups["comp"].Value;
            var shown = msg.Length > 400 ? msg[..400] + "…" : msg;
            var key = comp + "|" + Volatile().Replace(msg, "#");
            groups[key] = groups.TryGetValue(key, out var g)
                ? g with { Time = ts > g.Time ? ts : g.Time, Message = ts > g.Time ? shown : g.Message, Count = g.Count + 1 }
                : new DesktopLogFinding(ts, file, comp, shown, 1);
        }
        return groups.Values.OrderByDescending(f => f.Time).Take(max).ToList();
    }

    private static string TrimFraction(string ts)
    {
        var dot = ts.IndexOf('.');
        if (dot < 0) return ts;
        var end = dot + 1;
        while (end < ts.Length && char.IsDigit(ts[end])) end++;
        var digits = Math.Min(end - dot - 1, 7);
        return ts[..(dot + 1 + digits)] + ts[end..];
    }

    private static IEnumerable<string> ReadTail(string path, int bytes)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, fs.Length - bytes);
            fs.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            if (start > 0) reader.ReadLine(); // drop the partial first line
            var result = new List<string>();
            while (reader.ReadLine() is { } l) result.Add(l);
            return result;
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }
}
