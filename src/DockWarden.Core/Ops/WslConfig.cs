using System.Text.RegularExpressions;
using DockWarden.Core.Logging;

namespace DockWarden.Core.Ops;

/// <summary>
/// Minimal INI editor for %USERPROFILE%\.wslconfig that keeps every other line and comment as it was.
/// </summary>
public sealed partial class WslConfig
{
    private readonly List<string> _lines;

    private WslConfig(List<string> lines) => _lines = lines;

    public static WslConfig Parse(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1); // trailing newline
        return new WslConfig(lines);
    }

    public string ToText() => string.Join("\r\n", _lines) + "\r\n";

    [GeneratedRegex(@"^\s*\[(?<s>[^\]]+)\]\s*$")]
    private static partial Regex Section();

    [GeneratedRegex(@"^\s*(?<k>[A-Za-z0-9_.]+)\s*=\s*(?<v>.*?)\s*$")]
    private static partial Regex KeyValue();

    private (int Start, int End) FindSection(string section)
    {
        var start = -1;
        for (var i = 0; i < _lines.Count; i++)
        {
            var m = Section().Match(_lines[i]);
            if (!m.Success) continue;
            if (start >= 0) return (start, i);
            if (m.Groups["s"].Value.Trim().Equals(section, StringComparison.OrdinalIgnoreCase)) start = i;
        }
        return (start, _lines.Count);
    }

    public string? Get(string section, string key)
    {
        var (s, e) = FindSection(section);
        if (s < 0) return null;
        for (var i = s + 1; i < e; i++)
        {
            var m = KeyValue().Match(_lines[i]);
            if (m.Success && !_lines[i].TrimStart().StartsWith('#') &&
                m.Groups["k"].Value.Equals(key, StringComparison.OrdinalIgnoreCase))
                return StripComment(m.Groups["v"].Value);
        }
        return null;
    }

    /// <summary>Sets (or with null/empty removes) a key, editing in place; adds the section if missing.</summary>
    public void Set(string section, string key, string? value)
    {
        var (s, e) = FindSection(section);
        if (s >= 0)
        {
            for (var i = s + 1; i < e; i++)
            {
                var m = KeyValue().Match(_lines[i]);
                if (!m.Success || _lines[i].TrimStart().StartsWith('#') ||
                    !m.Groups["k"].Value.Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.IsNullOrWhiteSpace(value)) _lines.RemoveAt(i);
                else _lines[i] = $"{m.Groups["k"].Value}={value}";
                return;
            }
            if (string.IsNullOrWhiteSpace(value)) return;
            // Insert after the last non-blank line of the section.
            var at = e;
            while (at > s + 1 && string.IsNullOrWhiteSpace(_lines[at - 1])) at--;
            _lines.Insert(at, $"{key}={value}");
            return;
        }
        if (string.IsNullOrWhiteSpace(value)) return;
        if (_lines.Count > 0 && !string.IsNullOrWhiteSpace(_lines[^1])) _lines.Add("");
        _lines.Add($"[{section}]");
        _lines.Add($"{key}={value}");
    }

    private static string StripComment(string v)
    {
        var hash = v.IndexOf('#');
        return (hash >= 0 ? v[..hash] : v).Trim();
    }

    [GeneratedRegex(@"^\d+(\.\d+)?\s*(KB|MB|GB|TB)$", RegexOptions.IgnoreCase)]
    private static partial Regex SizeValue();

    public static bool IsSize(string? v) => string.IsNullOrWhiteSpace(v) || SizeValue().IsMatch(v.Trim());
}

public sealed class WslConfigFile(string path, AppLog log)
{
    public string Path => path;

    public string ReadText() => File.Exists(path) ? File.ReadAllText(path) : "";

    /// <summary>Copies the current file to .wslconfig.bak-YYYYMMDD-HHMMSS, then writes the new text. Returns the backup path.</summary>
    public string? Save(string newText)
    {
        string? backup = null;
        if (File.Exists(path))
        {
            backup = $"{path}.bak-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Copy(path, backup, overwrite: false);
        }
        File.WriteAllText(path, newText);
        log.Info("wslconfig", $"Saved {path}" + (backup is null ? "" : $" (backup {backup})"));
        return backup;
    }
}
