using System.Text.Json;

namespace DockWarden.Core.Logging;

public sealed record ProblemEntry(
    DateTimeOffset Time,
    string Source,
    string Message,
    string? Detail,
    int Repeats = 1);

/// <summary>
/// Two daily files in %LOCALAPPDATA%\DockWarden\logs:
///   activity-YYYYMMDD.log  - human-readable, everything (actions, state changes, problems)
///   problems-YYYYMMDD.log  - one JSON object per line, only problems, read back by the dashboard
/// Identical problems are written once per <see cref="RepeatWindow"/> and counted, so a dead
/// engine polled every two minutes does not flood the log.
/// </summary>
public sealed class AppLog
{
    public static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(30);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string _dir;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _gate = new();
    private readonly Dictionary<string, (DateTimeOffset LastWritten, int Suppressed)> _recent = new();

    public event Action<ProblemEntry>? ProblemLogged;

    public AppLog(string directory, Func<DateTimeOffset>? clock = null)
    {
        _dir = directory;
        _clock = clock ?? (() => DateTimeOffset.Now);
        Directory.CreateDirectory(_dir);
    }

    public string LogDirectory => _dir;

    public void Info(string category, string message) =>
        WriteActivity("INFO ", category, message);

    public void Warn(string category, string message) =>
        WriteActivity("WARN ", category, message);

    /// <summary>Cleanup actions (dry runs, removals, skips, space recovered) go to cleanup-YYYYMMDD.log and the activity log.</summary>
    public void Cleanup(string message)
    {
        var now = _clock();
        Append($"cleanup-{now:yyyyMMdd}.log", $"{now:yyyy-MM-dd HH:mm:ss zzz} {message}");
        WriteActivity("ACT  ", "cleanup", message.Trim());
    }

    /// <summary>Records a Docker/WSL problem. Returns false if it was suppressed as a repeat.</summary>
    public bool Problem(string source, string message, string? detail = null)
    {
        var now = _clock();
        var key = source + "|" + message;
        int repeats;
        lock (_gate)
        {
            if (_recent.TryGetValue(key, out var seen) && now - seen.LastWritten < RepeatWindow)
            {
                _recent[key] = (seen.LastWritten, seen.Suppressed + 1);
                return false;
            }
            repeats = 1 + (_recent.TryGetValue(key, out var prev) ? prev.Suppressed : 0);
            _recent[key] = (now, 0);
        }

        var entry = new ProblemEntry(now, source, message, Trim(detail, 2000), repeats);
        var suffix = repeats > 1 ? $" (seen {repeats}x since last entry)" : "";
        WriteActivity("ERROR", source, message + suffix + (detail is null ? "" : " | " + OneLine(Trim(detail, 500)!)));
        Append($"problems-{now:yyyyMMdd}.log", JsonSerializer.Serialize(entry, Json));
        ProblemLogged?.Invoke(entry);
        return true;
    }

    /// <summary>Reads problems back from the daily files, newest first.</summary>
    public IReadOnlyList<ProblemEntry> ReadRecentProblems(TimeSpan window, int max = 500)
    {
        var cutoff = _clock() - window;
        var result = new List<ProblemEntry>();
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(_dir, "problems-*.log")
                .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)
                .Take((int)Math.Ceiling(window.TotalDays) + 1);
        }
        catch (IOException) { return result; }

        foreach (var file in files)
        {
            foreach (var line in SafeReadLines(file))
            {
                try
                {
                    var e = JsonSerializer.Deserialize<ProblemEntry>(line, Json);
                    if (e is not null && e.Time >= cutoff) result.Add(e);
                }
                catch (JsonException) { /* skip a torn line */ }
            }
        }
        return result.OrderByDescending(e => e.Time).Take(max).ToList();
    }

    private void WriteActivity(string level, string category, string message)
    {
        var now = _clock();
        Append($"activity-{now:yyyyMMdd}.log", $"{now:yyyy-MM-dd HH:mm:ss.fff zzz} {level} [{category}] {message}");
    }

    private void Append(string fileName, string line)
    {
        lock (_gate)
        {
            try
            {
                // UTF-8 with BOM so Notepad and PowerShell 5.1's Get-Content both read it correctly.
                var path = Path.Combine(_dir, fileName);
                var encoding = File.Exists(path) ? new System.Text.UTF8Encoding(false) : new System.Text.UTF8Encoding(true);
                File.AppendAllText(path, line + Environment.NewLine, encoding);
            }
            catch (IOException) { /* logging must never crash the app */ }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static IEnumerable<string> SafeReadLines(string file)
    {
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            var lines = new List<string>();
            while (reader.ReadLine() is { } l) if (l.Length > 0) lines.Add(l);
            return lines;
        }
        catch (IOException) { return []; }
    }

    private static string? Trim(string? s, int max) =>
        s is null ? null : s.Length <= max ? s.Trim() : s[..max].Trim() + "…";

    private static string OneLine(string s) => s.ReplaceLineEndings(" | ");
}
