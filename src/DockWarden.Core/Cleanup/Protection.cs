using System.Text.RegularExpressions;

namespace DockWarden.Core.Cleanup;

public static class Glob
{
    /// <summary>Case-insensitive match with * and ? wildcards against the whole text.</summary>
    public static bool IsMatch(string pattern, string text)
    {
        var p = pattern.Trim();
        if (p.Length == 0) return false;
        var rx = "^" + Regex.Escape(p).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        return Regex.IsMatch(text, rx, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>The first pattern that matches any candidate, or null.</summary>
    public static string? FirstMatch(IEnumerable<string> patterns, IEnumerable<string> candidates)
    {
        var cands = candidates.Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
        return patterns.FirstOrDefault(p => cands.Any(c => IsMatch(p, c)));
    }
}

public static class ImageRefs
{
    /// <summary>Normalises "docker.io/library/postgres" → "postgres:latest" so refs from different tools compare equal.</summary>
    public static string Normalize(string reference)
    {
        var r = reference.Trim();
        var at = r.IndexOf('@');
        if (at >= 0) r = r[..at];
        if (r.StartsWith("docker.io/library/", StringComparison.OrdinalIgnoreCase)) r = r[18..];
        else if (r.StartsWith("docker.io/", StringComparison.OrdinalIgnoreCase)) r = r[10..];
        var slash = r.LastIndexOf('/');
        var colon = r.LastIndexOf(':');
        if (colon <= slash) r += ":latest";
        return r.ToLowerInvariant();
    }

    /// <summary>Strings an allow-list pattern is matched against: each tag and its repository without the tag.</summary>
    public static IEnumerable<string> MatchCandidates(IEnumerable<string> tags)
    {
        foreach (var t in tags)
        {
            yield return t;
            var slash = t.LastIndexOf('/');
            var colon = t.LastIndexOf(':');
            if (colon > slash) yield return t[..colon];
        }
    }
}
