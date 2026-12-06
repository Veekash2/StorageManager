using DockWarden.App.Theme;
using DockWarden.Core.Policy;
using DockWarden.Core.Storage;
using DockWarden.Core.Util;

namespace DockWarden.App.Storage;

/// <summary>Scheduled temp-file cleanup: off by default, confirmation to turn on, dry run, and a manual "run now".</summary>
internal sealed class TempCleanupForm : Form
{
    private readonly TrayContext _ctx;
    private readonly CheckBox _enabled = new() { Text = "Clean temp files automatically on a schedule", AutoSize = true, ForeColor = Neon.Orange, BackColor = Color.Transparent, Font = Neon.Body(10.5f) };
    private readonly RadioButton _daily = Radio("Every day at");
    private readonly TextBox _time = new() { Width = 70, BackColor = Neon.Surface, ForeColor = Neon.Cyan, BorderStyle = BorderStyle.FixedSingle };
    private readonly RadioButton _interval = Radio("Every");
    private readonly NumericUpDown _hours = Num(1, 720);
    private readonly NumericUpDown _days = Num(1, 3650);
    private readonly CheckBox _folders = new() { Text = "Then remove empty folders", AutoSize = true, ForeColor = Neon.Text, BackColor = Color.Transparent, Margin = new Padding(0, 6, 4, 6) };
    private readonly NeonButton _preview = new() { Text = "Dry run now", Width = 130 };
    private readonly NeonButton _runNow = new() { Text = "Run now…", Width = 120, Accent = Neon.Orange };
    private readonly NeonButton _save = new() { Text = "Save", Width = 90, Accent = Neon.Orange };
    private readonly Label _state = new();
    private readonly Label _listTitle = new();
    private readonly NeonListView _list = new() { Dock = DockStyle.Fill };
    private bool _busy;

    public TempCleanupForm(TrayContext ctx)
    {
        _ctx = ctx;
        Text = "DockWarden: Scheduled temp cleanup";
        BackColor = Neon.Void;
        ForeColor = Neon.Text;
        Font = Neon.Body();
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1240, 740);
        MinimumSize = new Size(1000, 560);
        Neon.UseDarkTitleBar(this);

        var s = _ctx.Settings.TempCleanup;
        _enabled.Checked = s.Enabled;
        _daily.Checked = s.Mode == PolicyMode.Daily;
        _interval.Checked = s.Mode == PolicyMode.EveryHours;
        _time.Text = s.DailyTime;
        _hours.Value = Math.Clamp(s.IntervalHours, 1, 720);
        _days.Value = Math.Clamp(s.MinAgeDays, 1, 3650);
        _folders.Checked = s.RemoveEmptyFolders;

        var left = new GridPanel { Dock = DockStyle.Left, Width = 420, Padding = new Padding(18, 16, 12, 12) };
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = Color.Transparent };
        flow.Controls.Add(_enabled);
        flow.Controls.Add(Caption("When"));
        flow.Controls.Add(Pair(_daily, _time, "(HH:mm)"));
        flow.Controls.Add(Pair(_interval, _hours, "hours"));
        flow.Controls.Add(Caption("What"));
        flow.Controls.Add(Pair(new Label { Text = "Temp files not changed for", AutoSize = true, ForeColor = Neon.Text, BackColor = Color.Transparent, Margin = new Padding(0, 8, 4, 6) }, _days, "days"));
        flow.Controls.Add(_folders);
        var roots = TempCleaner.Roots(FastScan.IsElevated);
        flow.Controls.Add(new Label
        {
            AutoSize = false, Width = 360, Height = 96, ForeColor = Neon.TextDim, BackColor = Color.Transparent, Font = Neon.Body(8.5f),
            Text = "Folders: " + (roots.Count == 0 ? "(none found)" : string.Join(", ", roots)) + "\n" +
                   "Files are deleted permanently (not to the Recycle Bin). A file counts as old only if it was neither created nor " +
                   "modified within the limit. Files in use are skipped, links are never followed, and every deleted file is logged.",
        });
        var row = new FlowLayoutPanel { AutoSize = true, BackColor = Color.Transparent, WrapContents = false };
        row.Controls.AddRange([_preview, _runNow, _save]);
        flow.Controls.Add(row);
        _state.AutoSize = false;
        _state.Width = 360;
        _state.Height = 140;
        _state.ForeColor = Neon.TextDim;
        _state.BackColor = Color.Transparent;
        _state.Font = Neon.Body(8.5f);
        flow.Controls.Add(_state);
        left.Controls.Add(flow);

        var right = new GridPanel { Dock = DockStyle.Fill, Padding = new Padding(6, 16, 18, 12) };
        _list.Columns.Add("File", 520);
        _list.Columns.Add("Size", 100);
        _list.Columns.Add("Last created/changed", 170);
        _listTitle.Dock = DockStyle.Top;
        _listTitle.Height = 28;
        _listTitle.Text = Neon.Track("Dry run: what would be deleted");
        _listTitle.ForeColor = Neon.Cyan;
        _listTitle.BackColor = Color.Transparent;
        _listTitle.Font = Neon.Body(8f);
        right.Controls.Add(_list);
        right.Controls.Add(_listTitle);

        Controls.Add(right);
        Controls.Add(left);

        _preview.Click += async (_, _) => await PreviewAsync();
        _runNow.Click += async (_, _) => await RunNowAsync();
        _save.Click += (_, _) => Save();
        FormClosing += (_, e) => { if (_busy) { e.Cancel = true; _state.Text = "Cleaning… wait for it to finish."; } };
        ShowState();
    }

    private TempCleanupSettings Current()
    {
        var s = _ctx.Settings.TempCleanup;
        return new TempCleanupSettings
        {
            Enabled = _enabled.Checked,
            Mode = _daily.Checked ? PolicyMode.Daily : PolicyMode.EveryHours,
            DailyTime = _time.Text.Trim(),
            IntervalHours = (int)_hours.Value,
            MinAgeDays = (int)_days.Value,
            RemoveEmptyFolders = _folders.Checked,
            EnabledAt = s.EnabledAt,
            LastRun = s.LastRun,
            LastAttempt = s.LastAttempt,
            LastResult = s.LastResult,
        };
    }

    private void ShowState()
    {
        var s = _ctx.Settings.TempCleanup;
        var next = PolicySchedule.NextRun(s, DateTimeOffset.Now);
        _state.ForeColor = Neon.TextDim;
        _state.Text =
            $"Status: {(s.Enabled ? "ON" : "off")}\n" +
            $"Next run: {(next is { } n ? n.LocalDateTime.ToString("ddd yyyy-MM-dd HH:mm") : "—")}\n" +
            $"Last run: {(s.LastRun is { } l ? l.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "never")}\n" +
            $"Last result: {s.LastResult ?? "—"}";
    }

    private void SetBusy(bool on)
    {
        _busy = on;
        _preview.Enabled = _runNow.Enabled = _save.Enabled = !on;
        UseWaitCursor = on;
        foreach (Control c in new Control[] { _preview, _runNow, _save }) c.Invalidate();
    }

    private async Task<List<TempPlan>> PlanAsync(int days) =>
        await Task.Run(() => TempCleaner.Roots(FastScan.IsElevated).Select(r => TempCleaner.Plan(r, days, DateTime.UtcNow)).ToList());

    public async Task PreviewAsync()
    {
        var s = Current();
        if (s.Validate() is { Count: > 0 } errors) { _state.Text = string.Join("\n", errors); _state.ForeColor = Neon.Red; return; }
        SetBusy(true);
        _state.Text = "Looking through the Temp folders…";
        try
        {
            var plans = await PlanAsync(s.MinAgeDays);
            _list.BeginUpdate();
            _list.Items.Clear();
            foreach (var f in plans.SelectMany(p => p.Files).OrderByDescending(f => f.Size).Take(5000))
            {
                var item = new ListViewItem(f.Path);
                item.SubItems.Add(new ListViewItem.ListViewSubItem(item, ByteSize.Format(f.Size)) { Tag = f.Size });
                item.SubItems.Add(new ListViewItem.ListViewSubItem(item, f.TouchedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm")) { Tag = f.TouchedUtc });
                _list.Items.Add(item);
            }
            _list.EndUpdate();
            var count = plans.Sum(p => p.Files.Count);
            var bytes = plans.Sum(p => p.Bytes);
            _listTitle.Text = Neon.Track("Dry run: what would be deleted") + (count > 5000 ? $"   (largest 5,000 of {count:N0} shown)" : "");
            _state.ForeColor = Neon.Cyan;
            _state.Text = $"Dry run: {count:N0} files, {ByteSize.Format(bytes)} would be deleted.\n" +
                          $"Kept (newer than {s.MinAgeDays} days): {plans.Sum(p => p.RecentFiles):N0} files, {ByteSize.Format(plans.Sum(p => p.RecentBytes))}.\n" +
                          "Nothing was deleted.";
            _ctx.Log.Cleanup($"TEMP DRY RUN: {count:N0} files, {ByteSize.Format(bytes)} older than {s.MinAgeDays} days in {string.Join(", ", plans.Select(p => p.Root))}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _state.Text = "Dry run failed: " + ex.Message;
            _state.ForeColor = Neon.Red;
        }
        finally { SetBusy(false); }
    }

    private async Task RunNowAsync()
    {
        var s = Current();
        if (s.Validate() is { Count: > 0 } errors) { _state.Text = string.Join("\n", errors); _state.ForeColor = Neon.Red; return; }
        SetBusy(true);
        List<TempPlan> plans;
        try { plans = await PlanAsync(s.MinAgeDays); }
        finally { SetBusy(false); }
        var count = plans.Sum(p => p.Files.Count);
        if (count == 0) { _state.Text = $"No temp files older than {s.MinAgeDays} days. Nothing to do."; _state.ForeColor = Neon.Green; return; }
        var ok = ConfirmDialog.Ask(this, "Clean temp files now",
            $"Permanently delete {count:N0} temp files ({ByteSize.Format(plans.Sum(p => p.Bytes))}) not changed for {s.MinAgeDays} days? " +
            "Files in use are skipped. This can't be undone.",
            string.Join(Environment.NewLine, plans.SelectMany(p => p.Files).OrderByDescending(f => f.Size).Take(40)
                .Select(f => $"{ByteSize.Format(f.Size),10}  {f.Path}")) + (count > 40 ? $"{Environment.NewLine}… and {count - 40:N0} more" : ""),
            "Delete them", Neon.Orange);
        if (!ok) { _state.Text = "Cancelled. Nothing was deleted."; return; }

        SetBusy(true);
        _state.Text = "Cleaning…";
        try
        {
            var r = await _ctx.TempCleanup.RunAsync(s, plans.Select(p => p.Root).ToList(), "MANUAL");
            _state.ForeColor = Neon.Green;
            _state.Text = "✓ " + r.Summary;
            _list.Items.Clear();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _state.Text = "Stopped: " + ex.Message;
            _state.ForeColor = Neon.Red;
            _ctx.Log.Problem("temp-cleanup", "Temp cleanup stopped", ex.Message);
        }
        finally { SetBusy(false); }
    }

    private void Save()
    {
        var s = Current();
        var errors = s.Validate();
        if (errors.Count > 0) { _state.Text = string.Join("\n", errors); _state.ForeColor = Neon.Red; return; }
        var wasOn = _ctx.Settings.TempCleanup.Enabled;
        if (s.Enabled && !wasOn)
        {
            var ok = ConfirmDialog.Ask(this, "Turn on scheduled temp cleanup",
                "DockWarden will permanently delete old temp files on this schedule, without asking each time. Run a dry run first to see what that means.",
                s.Describe() + Environment.NewLine + Environment.NewLine + "Folders: " + string.Join(", ", TempCleaner.Roots(FastScan.IsElevated)),
                "Turn it on", Neon.Orange);
            if (!ok) return;
            s.EnabledAt = DateTimeOffset.Now;
            s.LastAttempt = null;
        }
        if (!s.Enabled) s.EnabledAt = null;
        _ctx.Settings.TempCleanup = s;
        _ctx.SaveSettings();
        _ctx.Log.Info("temp-cleanup", s.Enabled ? "Scheduled temp cleanup ON: " + s.Describe() : "Scheduled temp cleanup off");
        ShowState();
    }

    private static RadioButton Radio(string t) => new() { Text = t, AutoSize = true, ForeColor = Neon.Text, BackColor = Color.Transparent, Margin = new Padding(0, 6, 4, 6) };
    private static NumericUpDown Num(int min, int max) => new() { Minimum = min, Maximum = max, Width = 64, BackColor = Neon.Surface, ForeColor = Neon.Cyan, BorderStyle = BorderStyle.FixedSingle };

    private static Control Pair(Control a, Control b, string unit)
    {
        var p = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Color.Transparent, Margin = new Padding(0) };
        p.Controls.Add(a);
        p.Controls.Add(b);
        p.Controls.Add(new Label { Text = unit, AutoSize = true, ForeColor = Neon.TextDim, BackColor = Color.Transparent, Margin = new Padding(4, 8, 0, 0) });
        return p;
    }

    private static Label Caption(string t) => new()
    {
        Text = Neon.Track(t), AutoSize = true, ForeColor = Neon.Cyan, BackColor = Color.Transparent, Font = Neon.Body(8f), Margin = new Padding(0, 14, 0, 6),
    };
}
