using System.Text.Json;
using DockWarden.Core.Logging;

namespace DockWarden.Core.Settings;

public sealed class AppSettings
{
    /// <summary>Tray is green while the vhdx is below this size (decimal GB).</summary>
    public double GreenBelowGb { get; set; } = 40;

    /// <summary>Tray is red above this size; amber in between.</summary>
    public double RedAboveGb { get; set; } = 80;

    /// <summary>Suggest "Shrink disk" when the vhdx is this much bigger than what Docker uses.</summary>
    public double ShrinkSuggestGb { get; set; } = 20;

    /// <summary>Host drive free space below this turns the tray amber; below half of it, red.</summary>
    public double HostFreeWarnGb { get; set; } = 20;

    public int RefreshSeconds { get; set; } = 120;

    /// <summary>Optional explicit path to the Docker data vhdx; auto-detected when empty.</summary>
    public string? VhdxPathOverride { get; set; }

    /// <summary>Image patterns (glob, e.g. "postgres:*") never selected for cleanup. Used from stage 2.</summary>
    public List<string> ProtectedImages { get; set; } = [];

    /// <summary>Volume name patterns never offered for removal. Used from stage 2.</summary>
    public List<string> ProtectedVolumes { get; set; } = [];

    /// <summary>Compose files whose images are protected even when the project has no containers.</summary>
    public List<string> ExtraComposeFiles { get; set; } = [];

    /// <summary>Last-used manual cleanup options (also the basis of the stage 4 schedule).</summary>
    public Cleanup.CleanupOptions Cleanup { get; set; } = new();

    /// <summary>Scheduled cleanup. Off by default.</summary>
    public Policy.PolicySettings Policy { get; set; } = new();

    public Policy.NotificationSettings Notifications { get; set; } = new();

    /// <summary>Scheduled temp-file cleanup. Off by default.</summary>
    public Storage.TempCleanupSettings TempCleanup { get; set; } = new();

    /// <summary>Set once start at login has been switched on by default (first run). The user's later choice is kept.</summary>
    public bool StartAtLoginDefaultApplied { get; set; }

    /// <summary>Also surface error lines from Docker Desktop's own logs in the Problems tab.</summary>
    public bool ScanDockerDesktopLogs { get; set; } = true;

    /// <summary>Engine "starting" for longer than this is logged as stuck.</summary>
    public int StuckStartingMinutes { get; set; } = 3;

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (GreenBelowGb <= 0) errors.Add("Green threshold must be above 0.");
        if (RedAboveGb <= GreenBelowGb) errors.Add("Red threshold must be above the green threshold.");
        if (ShrinkSuggestGb <= 0) errors.Add("Shrink suggestion must be above 0.");
        if (HostFreeWarnGb < 0) errors.Add("Host free warning cannot be negative.");
        if (RefreshSeconds is < 15 or > 3600) errors.Add("Refresh interval must be 15–3600 seconds.");
        if (StuckStartingMinutes is < 1 or > 60) errors.Add("Stuck-start limit must be 1–60 minutes.");
        if (!string.IsNullOrWhiteSpace(VhdxPathOverride) && !File.Exists(VhdxPathOverride))
            errors.Add($"vhdx override not found: {VhdxPathOverride}");
        return errors;
    }

    public AppSettings Clone() =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this))!;
}

public sealed class SettingsStore(string path, AppLog log)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public AppSettings Load()
    {
        if (!File.Exists(path)) return new AppSettings();
        try
        {
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Json) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            var backup = path + ".corrupt-" + DateTime.Now.ToString("yyyyMMddHHmmss");
            try { File.Move(path, backup); } catch (IOException) { }
            log.Problem("settings", "settings.json could not be read; defaults loaded", $"{ex.Message} (moved to {backup})");
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Json));
        File.Move(tmp, path, overwrite: true);
        log.Info("settings", "Settings saved");
    }
}
