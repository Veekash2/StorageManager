using DockWarden.App.Theme;
using DockWarden.Core.Storage;

namespace DockWarden.App.Storage;

/// <summary>Placeholder for "the rest" of a folder when only the largest entries are shown.</summary>
internal sealed record MoreItems(DirNode Dir, int Count, long Bytes);

internal static class StorageItems
{
    /// <summary>Sub-folders and files of a folder merged largest first; anything past <paramref name="max"/> is folded into one MoreItems.</summary>
    public static List<(object Item, long Size)> Entries(DirNode dir, int max)
    {
        var all = new List<(object Item, long Size)>(Math.Min(dir.Children.Count + dir.Files.Length, max + 1));
        int ci = 0, fi = 0;
        // Both lists are already sorted largest first: merge.
        while ((ci < dir.Children.Count || fi < dir.Files.Length) && all.Count < max)
        {
            var takeDir = fi >= dir.Files.Length || (ci < dir.Children.Count && dir.Children[ci].Size >= dir.Files[fi].Size);
            if (takeDir) { var c = dir.Children[ci++]; all.Add((c, c.Size)); }
            else { var f = dir.Files[fi++]; all.Add((new FileRef(dir, f), f.Size)); }
        }
        var restCount = dir.Children.Count - ci + dir.Files.Length - fi;
        if (restCount > 0)
        {
            long rest = 0;
            for (var i = ci; i < dir.Children.Count; i++) rest += dir.Children[i].Size;
            for (var i = fi; i < dir.Files.Length; i++) rest += dir.Files[i].Size;
            all.Add((new MoreItems(dir, restCount, rest), rest));
        }
        return all;
    }

    public static Color CategoryColor(string category) => category switch
    {
        FileCategories.Video => Color.FromArgb(255, 92, 160),
        FileCategories.Audio => Color.FromArgb(200, 120, 255),
        FileCategories.Image => Color.FromArgb(61, 220, 140),
        FileCategories.Archive => Color.FromArgb(255, 184, 0),
        FileCategories.DiskImage => Color.FromArgb(255, 90, 60),
        FileCategories.Program => Color.FromArgb(0, 200, 255),
        FileCategories.Data => Color.FromArgb(130, 140, 255),
        FileCategories.Document => Color.FromArgb(120, 200, 255),
        FileCategories.Code => Color.FromArgb(0, 210, 180),
        FileCategories.System => Color.FromArgb(150, 160, 170),
        _ => Color.FromArgb(95, 120, 135),
    };

    public static Color ColorOf(object item) => item switch
    {
        DirNode d when d.IsLink || (d.Flags & DirFlags.Denied) != 0 => Neon.Grey,
        DirNode => Neon.Cyan,
        FileRef f => CategoryColor(FileCategories.Of(f.File.Extension)),
        _ => Neon.TextDim,
    };

    public static string NameOf(object item) => item switch
    {
        DirNode d => d.Parent is null ? d.FullPath : d.Name,
        FileRef f => f.File.Name,
        MoreItems m => $"{m.Count:N0} smaller items",
        _ => "",
    };

    public static string? PathOf(object item) => item switch
    {
        DirNode d => d.FullPath,
        FileRef f => f.FullPath,
        _ => null,
    };

    public static string Date(long utcTicks) =>
        utcTicks <= 0 ? "" : new DateTime(utcTicks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd");
}
