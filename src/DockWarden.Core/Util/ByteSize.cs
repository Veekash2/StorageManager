using System.Globalization;
using System.Text.RegularExpressions;

namespace DockWarden.Core.Util;

/// <summary>
/// Docker prints sizes with decimal units (1 GB = 10^9 bytes) and an invariant '.' decimal separator.
/// DockWarden uses decimal GB everywhere so its numbers match `docker system df`.
/// </summary>
public static partial class ByteSize
{
    public const double GB = 1_000_000_000d;

    // Number, optional unit, then optionally a "(61%)" suffix and nothing else.
    [GeneratedRegex(@"^\s*(?<n>\d+(?:\.\d+)?)\s*(?<u>[kKMGTP]?i?B)?\s*(\([^)]*\))?\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex SizePattern();

    /// <summary>Parses "1.23GB", "512MB", "0B", "3.2GB (40%)", "12.5kB". Returns false for "N/A" or empty text.</summary>
    public static bool TryParse(string? text, out long bytes)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = SizePattern().Match(text);
        if (!m.Success) return false;
        if (!double.TryParse(m.Groups["n"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
            return false;

        var unit = m.Groups["u"].Success ? m.Groups["u"].Value : "B";
        double multiplier = unit switch
        {
            "B" => 1,
            "kB" or "KB" => 1e3,
            "MB" => 1e6,
            "GB" => 1e9,
            "TB" => 1e12,
            "PB" => 1e15,
            "KiB" or "kiB" => 1024d,
            "MiB" => 1024d * 1024,
            "GiB" => 1024d * 1024 * 1024,
            "TiB" => 1024d * 1024 * 1024 * 1024,
            _ => double.NaN,
        };
        if (double.IsNaN(multiplier)) return false;
        bytes = (long)Math.Round(n * multiplier);
        return true;
    }

    public static long ParseOrZero(string? text) => TryParse(text, out var b) ? b : 0;

    public static string Format(long bytes)
    {
        double b = bytes;
        string[] units = ["B", "kB", "MB", "GB", "TB"];
        var i = 0;
        while (Math.Abs(b) >= 1000 && i < units.Length - 1) { b /= 1000; i++; }
        return i == 0 ? $"{bytes} B" : $"{b:0.0} {units[i]}";
    }

    public static string FormatGb(long bytes) => $"{bytes / GB:0.0} GB";

    public static long FromGb(double gb) => (long)(gb * GB);
}
