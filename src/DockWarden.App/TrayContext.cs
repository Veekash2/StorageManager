using DockWarden.App.Theme;
using DockWarden.Core;
using DockWarden.Core.Cleanup;
using DockWarden.Core.Docker;
using DockWarden.Core.Logging;
using DockWarden.Core.Monitoring;
using DockWarden.Core.Ops;
using DockWarden.Core.Policy;
using DockWarden.Core.Process;
using DockWarden.Core.Settings;
using DockWarden.Core.Util;

namespace DockWarden.App;

/// <summary>
/// Owns the tray icon and the refresh timer. Refreshes are async (no UI-thread blocking) and never overlap.
/// </summary>
internal sealed class TrayContext : ApplicationContext
{
    private readonly AppLog _log;
    private readonly SettingsStore _store;
    private AppSettings _settings;
    private readonly MonitorService _monitor;
    private readonly NotifyIcon _tray;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly ToolStripMenuItem _statusItem;
    private DashboardForm? _dashboard;
    private Icon? _currentIcon;
    private bool _refreshing;

    public TrayContext(bool startTimers = true)
    {
        _log = new AppLog(AppPaths.LogDir);
        _store = new SettingsStore(AppPaths.SettingsFile, _log);
        _settings = _store.Load();
        _log.Info("app", $"DockWarden {Application.ProductVersion} started");

        var runner = new LoggingCommandRunner(new ProcessRunner(), _log);
        var docker = new DockerCli(runner, AppPaths.DockerCliPath,
            () => System.Diagnostics.Process.GetProcessesByName("Docker Desktop").Length > 0);
        _monitor = new MonitorService(docker, _log, () => _settings);
        Docker = docker;
        InputBuilder = new CleanupInputBuilder(docker, _log);
        Executor = new CleanupExecutor(docker, _log);
        VolumeRemover = new VolumeRemover(docker, _log);
        var ops = new SystemOps();
        Wsl = new WslCli(runner);
        var desktopExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Docker", "Docker", "Docker Desktop.exe");
        Repair = new RepairService(ops, Wsl, docker, _log, AppPaths.DockerLocalDir, desktopExe);
        Shrink = new ShrinkService(ops, Wsl, docker, _log, desktopExe, ElevatedCompact.RunAsync);
        Policy = new PolicyRunner(docker, InputBuilder, Executor, _log);
        TempCleanup = new DockWarden.Core.Storage.TempCleanupRunner(_log);
        Startup = new StartupRegistration(new RegistryRunKey(), Environment.ProcessPath ?? Application.ExecutablePath);
        if (startTimers && Startup.RepairPathIfMoved()) _log.Info("app", "Start-at-login entry updated to " + Startup.Command);
        if (startTimers && !_settings.StartAtLoginDefaultApplied)
        {
            try
            {
                if (Startup.EnableByDefaultOnce(false)) _log.Info("app", "Start at login enabled (first run default): " + Startup.Command);
                _settings.StartAtLoginDefaultApplied = true;
                _store.Save(_settings);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                _log.Problem("app", "Could not turn on start at login", ex.Message);
            }
        }

        _statusItem = new ToolStripMenuItem("Checking…") { Enabled = false };
        var menu = new ContextMenuStrip { Renderer = new NeonMenuRenderer(), Font = Neon.Body(9.5f), ShowImageMargin = false };
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open dashboard", null, (_, _) => ShowDashboard());
        menu.Items.Add("Refresh now", null, async (_, _) => await RefreshAsync());
        menu.Items.Add("Storage explorer (what's using space)…", null, (_, _) => ShowStorage());
        menu.Items.Add("Cleanup (dry run first)…", null, (_, _) => ShowCleanup());
        menu.Items.Add("Volumes…", null, (_, _) => ShowVolumes());
        menu.Items.Add("Shrink disk…", null, (_, _) => ShowShrink());
        menu.Items.Add("Repair Docker…", null, (_, _) => ShowRepair());
        menu.Items.Add("WSL limits (.wslconfig)…", null, (_, _) => ShowWslConfig());
        menu.Items.Add("Scheduled cleanup…", null, (_, _) => ShowPolicy());
        menu.Items.Add("Scheduled temp cleanup…", null, (_, _) => ShowTempCleanup());
        menu.Items.Add("Memory (what's using RAM)…", null, (_, _) => ShowMemory());
        menu.Items.Add("Settings…", null, (_, _) => ShowSettings());
        menu.Items.Add("Open logs folder", null, (_, _) => OpenLogs());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitThread());

        _tray = new NotifyIcon
        {
            Text = "DockWarden: checking…",
            Visible = startTimers,
            ContextMenuStrip = menu,
        };
        SetIcon(HealthLevel.Unknown, EngineState.Unknown);
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowDashboard(); };
        _tray.BalloonTipClicked += (_, _) => _balloonAction?.Invoke();

        _timer = new System.Windows.Forms.Timer { Interval = _settings.RefreshSeconds * 1000 };
        _timer.Tick += async (_, _) => await RefreshAsync();
        _policyTimer = new System.Windows.Forms.Timer { Interval = 60_000 };
        _policyTimer.Tick += async (_, _) => { await CheckPolicyAsync(); await CheckTempCleanupAsync(); };
        if (!startTimers) return;
        _timer.Start();
        _policyTimer.Start();

        // First refresh once the message loop is running.
        var kick = new System.Windows.Forms.Timer { Interval = 300 };
        kick.Tick += async (_, _) => { kick.Stop(); kick.Dispose(); await RefreshAsync(); };
        kick.Start();
    }

    public AppSettings Settings => _settings;
    public DockerCli Docker { get; }
    public CleanupInputBuilder InputBuilder { get; }
    public CleanupExecutor Executor { get; }
    public VolumeRemover VolumeRemover { get; }
    private CleanupForm? _cleanup;
    private VolumesForm? _volumes;

    public WslCli Wsl { get; }
    public RepairService Repair { get; }
    public ShrinkService Shrink { get; }
    private ShrinkForm? _shrinkForm;
    private RepairForm? _repairForm;
    private WslConfigForm? _wslForm;
    private int _maintenance;
    private Action? _balloonAction;
    private readonly NoticeTracker _notices = new();
    private readonly System.Windows.Forms.Timer _policyTimer;
    private bool _policyRunning;
    private PolicyForm? _policyForm;
    private DockWarden.App.Storage.StorageForm? _storageForm;
    public void ShowStorage() => ShowSingle(ref _storageForm, () => new DockWarden.App.Storage.StorageForm(this));

    public PolicyRunner Policy { get; }
    public StartupRegistration Startup { get; }

    public void ShowPolicy() => ShowSingle(ref _policyForm, () => new PolicyForm(this));

    public DockWarden.Core.Storage.TempCleanupRunner TempCleanup { get; }
    private DockWarden.App.Storage.TempCleanupForm? _tempForm;
    private bool _tempRunning;
    private DockWarden.App.Memory.MemoryForm? _memoryForm;
    public void ShowMemory() => ShowSingle(ref _memoryForm, () => new DockWarden.App.Memory.MemoryForm(this));

    public void ShowTempCleanup() => ShowSingle(ref _tempForm, () => new DockWarden.App.Storage.TempCleanupForm(this));

    /// <summary>Runs the scheduled temp cleanup when due (independent of Docker; one run at a time).</summary>
    private async Task CheckTempCleanupAsync()
    {
        var s = _settings.TempCleanup;
        var now = DateTimeOffset.Now;
        if (_tempRunning || !DockWarden.Core.Policy.PolicySchedule.IsDue(s, now)) return;
        _tempRunning = true;
        s.LastAttempt = now;
        try
        {
            var roots = DockWarden.Core.Storage.TempCleaner.Roots(DockWarden.App.Storage.FastScan.IsElevated);
            var r = await TempCleanup.RunAsync(s, roots, "SCHEDULE");
            s.LastRun = now;
            s.LastResult = r.Summary;
            if (_settings.Notifications.PolicyResults && r.Deleted > 0)
                Notify("Temp files cleaned", r.Summary, ToolTipIcon.Info, OpenLogs);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s.LastResult = "failed: " + ex.Message;
            _log.Problem("temp-cleanup", "Scheduled temp cleanup failed", ex.Message);
        }
        finally
        {
            SaveSettings();
            _tempRunning = false;
        }
    }

    /// <summary>Shows a notification (Windows 10/11 render tray balloons as toasts). Click runs <paramref name="onClick"/>.</summary>
    public void Notify(string title, string text, ToolTipIcon icon, Action? onClick = null)
    {
        if (!_settings.Notifications.Enabled || !_tray.Visible) return;
        _balloonAction = onClick ?? ShowDashboard;
        _tray.ShowBalloonTip(15000, title, text, icon);
    }

    /// <summary>Runs the scheduled cleanup when due. Skips (and retries later) during other operations or when the engine is down.</summary>
    private async Task CheckPolicyAsync()
    {
        var p = _settings.Policy;
        var now = DateTimeOffset.Now;
        if (_policyRunning || !DockWarden.Core.Policy.PolicySchedule.IsDue(p, now)) return;

        p.LastAttempt = now;
        if (InMaintenance)
        {
            p.LastResult = "skipped: another operation was running";
            _log.Cleanup("POLICY skipped: another operation was running; will retry");
            SaveSettings();
            return;
        }

        _policyRunning = true;
        BeginMaintenance();
        try
        {
            var outcome = await Policy.RunAsync(p, _settings.ProtectedImages, _settings.ExtraComposeFiles);
            p.LastResult = outcome.Message;
            if (outcome.Kind != PolicyOutcomeKind.Skipped) p.LastRun = now;
            SaveSettings();
            if (_settings.Notifications.PolicyResults && outcome.Kind is PolicyOutcomeKind.Ran or PolicyOutcomeKind.Failed)
                Notify(outcome.Kind == PolicyOutcomeKind.Ran ? "Scheduled cleanup done" : "Scheduled cleanup had problems",
                    outcome.Message, outcome.Kind == PolicyOutcomeKind.Ran ? ToolTipIcon.Info : ToolTipIcon.Warning, OpenLogs);
        }
        finally
        {
            EndMaintenance();
            _policyRunning = false;
            _ = RefreshAsync();
        }
    }

    /// <summary>While shrink/repair run, scheduled refreshes pause so the intended stop isn't logged as a problem.</summary>
    public bool InMaintenance => _maintenance > 0;
    public void BeginMaintenance() { _maintenance++; _log.Info("app", "Maintenance started: monitoring paused"); }
    public void EndMaintenance()
    {
        if (_maintenance == 0) return;
        if (--_maintenance == 0) _log.Info("app", "Maintenance finished: monitoring resumed");
    }

    public void ShowShrink() => ShowSingle(ref _shrinkForm, () => new ShrinkForm(this));
    public void ShowRepair() => ShowSingle(ref _repairForm, () => new RepairForm(this));
    public void ShowWslConfig() => ShowSingle(ref _wslForm, () => new WslConfigForm(this));

    public void SaveSettings() => _store.Save(_settings);

    public void ShowCleanup() => ShowSingle(ref _cleanup, () => new CleanupForm(this));

    public void ShowVolumes() => ShowSingle(ref _volumes, () => new VolumesForm(this));

    private static void ShowSingle<T>(ref T? field, Func<T> create) where T : Form
    {
        if (field is null || field.IsDisposed) field = create();
        field.Show();
        if (field.WindowState == FormWindowState.Minimized) field.WindowState = FormWindowState.Normal;
        field.Activate();
    }
    public AppLog Log => _log;
    public MonitorSnapshot? LastSnapshot => _monitor.Last;
    public event Action<MonitorSnapshot>? SnapshotUpdated;
    public event Action<bool>? RefreshingChanged;

    public async Task RefreshAsync()
    {
        if (_refreshing || InMaintenance) return;
        _refreshing = true;
        RefreshingChanged?.Invoke(true);
        try
        {
            var snap = await _monitor.RefreshAsync();
            if (snap is null) return;
            Apply(snap);
        }
        catch (Exception ex)
        {
            _log.Problem("monitor", "Refresh failed unexpectedly", ex.ToString());
        }
        finally
        {
            _refreshing = false;
            RefreshingChanged?.Invoke(false);
        }
    }

    private void Apply(MonitorSnapshot snap)
    {
        var level = HealthEvaluator.Overall(snap, _settings);
        SetIcon(level, snap.Engine.State);
        _tray.Text = HealthEvaluator.Tooltip(snap);
        _statusItem.Text = snap.Vhdx is null
            ? $"vhdx not found · engine {snap.Engine.Label}"
            : $"vhdx {ByteSize.FormatGb(snap.Vhdx.SizeOnDisk)} · engine {snap.Engine.Label}";
        // Windows shows one balloon at a time; the most urgent notice wins.
        var notice = _notices.Evaluate(snap, _settings).OrderByDescending(n => n.Kind).FirstOrDefault();
        if (notice is not null)
        {
            _log.Info("notify", $"{notice.Title}: {notice.Text}");
            Notify(notice.Title, notice.Text,
                notice.Kind is NoticeKind.EngineStuck or NoticeKind.HostLow ? ToolTipIcon.Warning : ToolTipIcon.Info,
                notice.Kind switch
                {
                    NoticeKind.EngineStuck => ShowRepair,
                    NoticeKind.ShrinkSuggested => ShowShrink,
                    _ => ShowDashboard,
                });
        }
        SnapshotUpdated?.Invoke(snap);
    }

    private void SetIcon(HealthLevel level, EngineState engine)
    {
        var size = SystemInformation.SmallIconSize.Width;
        var icon = TrayIconRenderer.Render(level, engine, Math.Max(16, size));
        var old = _currentIcon;
        _tray.Icon = icon;
        _currentIcon = icon;
        old?.Dispose();
    }

    private void ShowDashboard()
    {
        if (_dashboard is null || _dashboard.IsDisposed)
        {
            _dashboard = new DashboardForm(this);
            _dashboard.FormClosed += (_, _) => _dashboard = null;
        }
        _dashboard.Show();
        if (_dashboard.WindowState == FormWindowState.Minimized) _dashboard.WindowState = FormWindowState.Normal;
        _dashboard.Activate();
    }

    public void ShowSettings()
    {
        using var form = new SettingsForm(_settings.Clone(), Startup.IsEnabled);
        if (form.ShowDialog() != DialogResult.OK) return;
        var policy = _settings.Policy; // owned by the Scheduled cleanup window and the scheduler
        var temp = _settings.TempCleanup; // owned by the temp cleanup window and the scheduler
        _settings = form.Result;
        _settings.Policy = policy;
        _settings.TempCleanup = temp;
        try
        {
            if (form.StartAtLogin && !Startup.IsEnabled) { Startup.Enable(); _log.Info("app", "Start at login enabled: " + Startup.Command); }
            if (!form.StartAtLogin && Startup.IsEnabled) { Startup.Disable(); _log.Info("app", "Start at login disabled"); }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            _log.Problem("app", "Could not change start at login", ex.Message);
        }
        _store.Save(_settings);
        _timer.Interval = _settings.RefreshSeconds * 1000;
        if (_monitor.Last is { } last) Apply(last);
        _ = RefreshAsync();
    }

    public void OpenLogs()
    {
        Directory.CreateDirectory(AppPaths.LogDir);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", AppPaths.LogDir) { UseShellExecute = true });
    }

    public void ReportCrash(Exception ex)
    {
        _log.Problem("app", "Unhandled UI exception", ex.ToString());
    }

    protected override void ExitThreadCore()
    {
        _log.Info("app", "DockWarden exiting");
        _timer.Stop();
        _policyTimer.Stop();
        _tray.Visible = false;
        _dashboard?.Close();
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _policyTimer.Dispose();
            _tray.Dispose();
            _currentIcon?.Dispose();
        }
        base.Dispose(disposing);
    }
}
