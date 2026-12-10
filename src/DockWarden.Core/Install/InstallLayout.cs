namespace DockWarden.Core.Install;

/// <summary>
/// Per-user install (no admin): the exe goes to %LOCALAPPDATA%\Programs\DockWarden, a shortcut goes in the
/// Start menu, and an entry in Apps &amp; features points at "DockWarden.exe --uninstall".
/// Settings and logs stay in %LOCALAPPDATA%\DockWarden and are never removed by uninstall.
/// </summary>
public sealed record InstallLayout(string InstallDir, string ExePath, string StartMenuShortcut)
{
    public const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DockWarden";
    public const string DisplayName = "DockWarden";

    public static InstallLayout For(string localAppData, string startMenuPrograms)
    {
        var dir = Path.Combine(localAppData, "Programs", AppPaths.AppName);
        return new(dir, Path.Combine(dir, AppPaths.AppName + ".exe"), Path.Combine(startMenuPrograms, AppPaths.AppName + ".lnk"));
    }

    public static InstallLayout Current =>
        For(AppPaths.LocalAppData, Environment.GetFolderPath(Environment.SpecialFolder.Programs));

    public bool IsInstalledExe(string? exePath) =>
        exePath is not null && string.Equals(Path.GetFullPath(exePath), Path.GetFullPath(ExePath), StringComparison.OrdinalIgnoreCase);

    /// <summary>Running "DockWardenSetup.exe" (any name containing "setup") starts the installer instead of the tray app.</summary>
    public static bool IsSetupName(string? exePath) =>
        exePath is not null && Path.GetFileNameWithoutExtension(exePath).Contains("setup", StringComparison.OrdinalIgnoreCase);

    /// <summary>Values for the Apps &amp; features (Add/Remove Programs) entry.</summary>
    public IReadOnlyDictionary<string, object> UninstallValues(string version, long exeBytes) => new Dictionary<string, object>
    {
        ["DisplayName"] = DisplayName,
        ["DisplayVersion"] = version,
        ["Publisher"] = DisplayName,
        ["DisplayIcon"] = ExePath,
        ["InstallLocation"] = InstallDir,
        ["UninstallString"] = $"\"{ExePath}\" --uninstall",
        ["QuietUninstallString"] = $"\"{ExePath}\" --uninstall",
        ["EstimatedSize"] = (int)Math.Min(int.MaxValue, exeBytes / 1024), // KB
        ["NoModify"] = 1,
        ["NoRepair"] = 1,
    };
}
