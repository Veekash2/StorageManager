namespace DockWarden.Core.Storage;

public sealed record DeleteGuardContext(
    string WindowsDir, string ProgramFiles, string ProgramFilesX86, string ProgramData,
    string UserProfile, string LocalAppData, string RoamingAppData, string DockerLocalDir, string OwnDataDir, string OwnExeDir)
{
    public static DeleteGuardContext Current() => new(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        AppPaths.DockerLocalDir,
        AppPaths.AppDataDir,
        AppContext.BaseDirectory);
}

/// <summary>
/// Decides whether the storage explorer may move a path to the Recycle Bin. Returns null when allowed,
/// otherwise the reason it is refused. System, program, Docker/WSL and profile folders are always refused.
/// </summary>
public static class DeleteGuard
{
    private static readonly string[] RootSystemNames =
        ["pagefile.sys", "hiberfil.sys", "swapfile.sys", "bootmgr", "BOOTNXT", "Boot", "Recovery", "System Volume Information", "Config.Msi", "Documents and Settings"];

    private static readonly string[] ProfileFolders =
        ["Desktop", "Documents", "Downloads", "Pictures", "Music", "Videos", "OneDrive", "AppData", "Favorites", "Contacts", "Links", "Saved Games", "Searches", "3D Objects"];

    public static string? Check(string path, bool isDirectory, DeleteGuardContext ctx, bool isLink = false)
    {
        string full;
        try { full = Path.GetFullPath(path).TrimEnd('\\'); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return "Not a valid path."; }

        var root = (Path.GetPathRoot(full) ?? "").TrimEnd('\\');
        if (full.Length <= root.Length) return "A whole drive can't be deleted.";
        if (isLink) return "This is a link (junction/symlink) to another folder; it isn't deleted from here.";

        var name = Path.GetFileName(full);
        var parent = Path.GetDirectoryName(full)?.TrimEnd('\\') ?? "";
        if (Same(parent, root) && (name.StartsWith('$') || RootSystemNames.Contains(name, StringComparer.OrdinalIgnoreCase)))
            return "Windows system file or folder. Leave it to Windows (see the Space hogs tab for advice).";

        if (Under(full, ctx.WindowsDir)) return "Inside the Windows folder. Use Disk Cleanup or Storage Sense instead.";
        if (Under(full, ctx.ProgramFiles) || Under(full, ctx.ProgramFilesX86)) return "Installed program files. Uninstall the program instead.";
        if (Under(full, ctx.ProgramData)) return "Shared program data. Uninstall or clean it from the program that owns it.";
        if (Under(full, ctx.DockerLocalDir)) return "Docker's own files. Use DockWarden Cleanup, Volumes or Shrink disk instead.";
        if (Under(full, ctx.OwnDataDir) || Under(full, ctx.OwnExeDir.TrimEnd('\\'))) return "DockWarden's own files.";

        var ext = Path.GetExtension(full);
        if (!isDirectory && ext.ToLowerInvariant() is ".vhdx" or ".vhd" or ".avhdx")
            return "Virtual disk that WSL, Docker or Hyper-V may be using. Remove it from its owner (e.g. wsl --unregister).";

        var usersRoot = Path.GetDirectoryName(ctx.UserProfile.TrimEnd('\\'))?.TrimEnd('\\') ?? "";
        if (Same(full, usersRoot) || Same(parent, usersRoot)) return "A user profile folder. Delete what's inside instead.";
        if (Same(parent, ctx.UserProfile) && isDirectory && ProfileFolders.Contains(name, StringComparer.OrdinalIgnoreCase))
            return "A main profile folder. Delete what's inside instead.";
        if (Same(full, ctx.LocalAppData) || Same(full, ctx.RoamingAppData)) return "The AppData folder itself. Delete what's inside instead.";
        if (Same(parent, ctx.LocalAppData) && Same(name, "Packages")) return "Store app and WSL data. Uninstall apps or distros instead.";
        if (Under(full, Path.Combine(ctx.LocalAppData, "Packages")) && name.Equals("ext4.vhdx", StringComparison.OrdinalIgnoreCase))
            return "WSL distro disk. Use wsl --unregister instead.";

        return null;
    }

    private static bool Same(string a, string b) => string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    public static bool Under(string path, string folder)
    {
        if (string.IsNullOrEmpty(folder)) return false;
        folder = folder.TrimEnd('\\');
        return Same(path, folder) || path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase);
    }
}
