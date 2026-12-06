namespace DockWarden.Core;

public static class AppPaths
{
    public const string AppName = "DockWarden";

    public static string LocalAppData =>
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static string AppDataDir => Path.Combine(LocalAppData, AppName);
    public static string LogDir => Path.Combine(AppDataDir, "logs");
    public static string SettingsFile => Path.Combine(AppDataDir, "settings.json");

    public static string DockerLocalDir => Path.Combine(LocalAppData, "Docker");
    public static string DockerDesktopLogDir => Path.Combine(DockerLocalDir, "log", "host");

    public static string DockerCliPath
    {
        get
        {
            var bundled = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Docker", "Docker", "resources", "bin", "docker.exe");
            return File.Exists(bundled) ? bundled : "docker";
        }
    }
}
