using DockWarden.App.Theme;
using DockWarden.Core.Settings;

namespace DockWarden.App;

internal sealed class SettingsForm : Form
{
    private readonly AppSettings _s;
    private readonly NumericUpDown _green = Num(1, 2000, 0);
    private readonly NumericUpDown _red = Num(1, 4000, 0);
    private readonly NumericUpDown _shrink = Num(1, 1000, 0);
    private readonly NumericUpDown _hostFree = Num(0, 2000, 0);
    private readonly NumericUpDown _refresh = Num(15, 3600, 0);
    private readonly NumericUpDown _stuck = Num(1, 60, 0);
    private readonly TextBox _vhdx = Box();
    private readonly TextBox _protImages = Box(multiline: true);
    private readonly TextBox _protVolumes = Box(multiline: true);
    private readonly TextBox _composeFiles = Box(multiline: true);
    private readonly CheckBox _scanLogs = new() { Text = "Show errors from Docker Desktop's own logs", ForeColor = Neon.Text, AutoSize = true, BackColor = Color.Transparent };
    private readonly Label _error = new() { ForeColor = Neon.Red, AutoSize = true, BackColor = Color.Transparent };
    private readonly CheckBox _startAtLogin = Flag("Start DockWarden when I sign in to Windows");
    private readonly CheckBox _notify = Flag("Show notifications");
    private readonly CheckBox _notifyPolicy = Flag("    …scheduled cleanup results");
    private readonly CheckBox _notifyDisk = Flag("    …vhdx turns red / host drive low");
    private readonly CheckBox _notifyShrink = Flag("    …shrink would free a lot (at most daily)");
    private readonly CheckBox _notifyEngine = Flag("    …engine hung or stuck starting (offers Repair)");

    public AppSettings Result => _s;
    public bool StartAtLogin => _startAtLogin.Checked;

    private static CheckBox Flag(string text) => new() { Text = text, ForeColor = Neon.Text, AutoSize = true, BackColor = Color.Transparent };

    public SettingsForm(AppSettings settings, bool startAtLogin)
    {
        _s = settings;
        _startAtLogin.Checked = startAtLogin;
        var n = _s.Notifications;
        _notify.Checked = n.Enabled;
        _notifyPolicy.Checked = n.PolicyResults;
        _notifyDisk.Checked = n.DiskThresholds;
        _notifyShrink.Checked = n.ShrinkSuggestion;
        _notifyEngine.Checked = n.EngineProblems;
        Text = "DockWarden: Settings";
        BackColor = Neon.Void;
        ForeColor = Neon.Text;
        Font = Neon.Body();
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(660, 860);
        Neon.UseDarkTitleBar(this);

        _green.Value = (decimal)_s.GreenBelowGb;
        _red.Value = (decimal)_s.RedAboveGb;
        _shrink.Value = (decimal)_s.ShrinkSuggestGb;
        _hostFree.Value = (decimal)_s.HostFreeWarnGb;
        _refresh.Value = _s.RefreshSeconds;
        _stuck.Value = _s.StuckStartingMinutes;
        _vhdx.Text = _s.VhdxPathOverride ?? "";
        _protImages.Text = string.Join(Environment.NewLine, _s.ProtectedImages);
        _protVolumes.Text = string.Join(Environment.NewLine, _s.ProtectedVolumes);
        _composeFiles.Text = string.Join(Environment.NewLine, _s.ExtraComposeFiles);
        _scanLogs.Checked = _s.ScanDockerDesktopLogs;

        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(20), BackColor = Color.Transparent,
            AutoScroll = true,
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 260));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        Row(grid, "Tray green below (GB)", _green);
        Row(grid, "Tray red above (GB)", _red);
        Row(grid, "Suggest shrink when slack ≥ (GB)", _shrink);
        Row(grid, "Warn when host free < (GB)", _hostFree);
        Row(grid, "Refresh every (seconds)", _refresh);
        Row(grid, "Log engine as stuck after (min)", _stuck);
        Row(grid, "vhdx path (blank = auto-detect)", _vhdx);
        Row(grid, "Protected images (one glob per line, e.g. postgres:*)", _protImages, 70);
        Row(grid, "Protected volumes (one glob per line)", _protVolumes, 70);
        Row(grid, "Extra compose files to protect (one path per line)", _composeFiles, 70);
        foreach (var cb in new[] { _scanLogs, _startAtLogin, _notify, _notifyPolicy, _notifyDisk, _notifyShrink, _notifyEngine })
        {
            grid.Controls.Add(cb);
            grid.SetColumnSpan(cb, 2);
        }
        grid.Controls.Add(_error);
        grid.SetColumnSpan(_error, 2);

        var ok = new NeonButton { Text = "Save", Width = 120 };
        var cancel = new NeonButton { Text = "Cancel", Width = 120, Accent = Neon.TextDim };
        ok.Click += (_, _) => Save();
        cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, Height = 56, FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(14, 8, 14, 8), BackColor = Neon.Surface,
        };
        buttons.Controls.AddRange([ok, cancel]);
        CancelButton = cancel;

        Controls.Add(grid);
        Controls.Add(buttons);
    }

    private void Save()
    {
        _s.GreenBelowGb = (double)_green.Value;
        _s.RedAboveGb = (double)_red.Value;
        _s.ShrinkSuggestGb = (double)_shrink.Value;
        _s.HostFreeWarnGb = (double)_hostFree.Value;
        _s.RefreshSeconds = (int)_refresh.Value;
        _s.StuckStartingMinutes = (int)_stuck.Value;
        _s.VhdxPathOverride = string.IsNullOrWhiteSpace(_vhdx.Text) ? null : _vhdx.Text.Trim().Trim('"');
        _s.ProtectedImages = Lines(_protImages.Text);
        _s.ProtectedVolumes = Lines(_protVolumes.Text);
        _s.ExtraComposeFiles = Lines(_composeFiles.Text).Select(l => l.Trim('"')).ToList();
        _s.ScanDockerDesktopLogs = _scanLogs.Checked;
        _s.Notifications.Enabled = _notify.Checked;
        _s.Notifications.PolicyResults = _notifyPolicy.Checked;
        _s.Notifications.DiskThresholds = _notifyDisk.Checked;
        _s.Notifications.ShrinkSuggestion = _notifyShrink.Checked;
        _s.Notifications.EngineProblems = _notifyEngine.Checked;

        var errors = _s.Validate();
        if (errors.Count > 0)
        {
            _error.Text = string.Join(Environment.NewLine, errors);
            return;
        }
        DialogResult = DialogResult.OK;
        Close();
    }

    private static List<string> Lines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();

    private static void Row(TableLayoutPanel grid, string label, Control input, int height = 30)
    {
        grid.Controls.Add(new Label
        {
            Text = label, ForeColor = Neon.TextDim, AutoSize = false, Width = 250, Height = height,
            TextAlign = ContentAlignment.MiddleLeft, BackColor = Color.Transparent,
        });
        input.Height = height;
        input.Dock = DockStyle.Fill;
        grid.Controls.Add(input);
    }

    private static NumericUpDown Num(int min, int max, int decimals) => new()
    {
        Minimum = min, Maximum = max, DecimalPlaces = decimals,
        BackColor = Neon.Surface, ForeColor = Neon.Cyan, BorderStyle = BorderStyle.FixedSingle,
    };

    private static TextBox Box(bool multiline = false) => new()
    {
        Multiline = multiline, ScrollBars = multiline ? ScrollBars.Vertical : ScrollBars.None,
        BackColor = Neon.Surface, ForeColor = Neon.Cyan, BorderStyle = BorderStyle.FixedSingle,
    };
}
