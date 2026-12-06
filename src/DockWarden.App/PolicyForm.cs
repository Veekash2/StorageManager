using DockWarden.App.Theme;
using DockWarden.Core.Cleanup;
using DockWarden.Core.Docker;
using DockWarden.Core.Policy;
using DockWarden.Core.Util;

namespace DockWarden.App;

/// <summary>Scheduled cleanup settings. Off by default; turning it on needs a confirmation that spells out what will run unattended.</summary>
internal sealed class PolicyForm : Form
{
    private readonly TrayContext _ctx;
    private readonly CheckBox _enabled = new() { Text = "Run cleanup automatically on a schedule", AutoSize = true, ForeColor = Neon.Orange, BackColor = Color.Transparent, Font = Neon.Body(10.5f) };
    private readonly RadioButton _daily = Radio("Every day at");
    private readonly TextBox _time = new() { Width = 70, BackColor = Neon.Surface, ForeColor = Neon.Cyan, BorderStyle = BorderStyle.FixedSingle };
    private readonly RadioButton _interval = Radio("Every");
    private readonly NumericUpDown _hours = Num(1, 720);
    private readonly CheckBox _containers = Check("Stopped containers older than");
    private readonly NumericUpDown _containerDays = Num(1, 3650);
    private readonly CheckBox _dangling = Check("Dangling images");
    private readonly CheckBox _oldImages = Check("Unused images older than");
    private readonly NumericUpDown _imageDays = Num(1, 3650);
    private readonly CheckBox _cache = Check("Trim build cache to");
    private readonly NumericUpDown _cacheGb = Num(0, 2000);
    private readonly NeonButton _preview = new() { Text = "Dry run now", Width = 170 };
    private readonly NeonButton _save = new() { Text = "Save", Width = 120, Accent = Neon.Orange };
    private readonly Label _state = new();
    private readonly NeonListView _list = new() { Dock = DockStyle.Fill };

    public PolicyForm(TrayContext ctx)
    {
        _ctx = ctx;
        Text = "DockWarden: Scheduled cleanup";
        BackColor = Neon.Void;
        ForeColor = Neon.Text;
        Font = Neon.Body();
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1180, 720);
        MinimumSize = new Size(980, 560);
        Neon.UseDarkTitleBar(this);

        var p = _ctx.Settings.Policy;
        _enabled.Checked = p.Enabled;
        _daily.Checked = p.Mode == PolicyMode.Daily;
        _interval.Checked = p.Mode == PolicyMode.EveryHours;
        _time.Text = p.DailyTime;
        _hours.Value = Math.Clamp(p.IntervalHours, 1, 720);
        _containers.Checked = p.Rules.RemoveStoppedContainers;
        _containerDays.Value = Math.Max(1, p.Rules.StoppedContainerMinDays);
        _dangling.Checked = p.Rules.RemoveDanglingImages;
        _oldImages.Checked = p.Rules.RemoveOldUnusedImages;
        _imageDays.Value = Math.Max(1, p.Rules.UnusedImageMinDays);
        _cache.Checked = p.Rules.TrimBuildCache;
        _cacheGb.Value = (decimal)p.Rules.BuildCacheCapGb;

        var left = new GridPanel { Dock = DockStyle.Left, Width = 380, Padding = new Padding(18, 16, 12, 12) };
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = Color.Transparent };
        flow.Controls.Add(_enabled);
        flow.Controls.Add(Caption("When"));
        flow.Controls.Add(Pair(_daily, _time, "(HH:mm)"));
        flow.Controls.Add(Pair(_interval, _hours, "hours"));
        flow.Controls.Add(Caption("What (never volumes, never shrink)"));
        flow.Controls.Add(Pair(_containers, _containerDays, "days"));
        flow.Controls.Add(_dangling);
        flow.Controls.Add(Pair(_oldImages, _imageDays, "days"));
        flow.Controls.Add(Pair(_cache, _cacheGb, "GB"));
        flow.Controls.Add(new Label
        {
            AutoSize = false, Width = 340, Height = 64, ForeColor = Neon.TextDim, BackColor = Color.Transparent, Font = Neon.Body(8.5f),
            Text = "Same protections as manual cleanup: running containers, compose projects, images in use and the allow-list are never touched. Skipped if the engine is down.",
        });
        var row = new FlowLayoutPanel { AutoSize = true, BackColor = Color.Transparent };
        row.Controls.AddRange([_preview, _save]);
        flow.Controls.Add(row);
        _state.AutoSize = false;
        _state.Width = 340;
        _state.Height = 120;
        _state.ForeColor = Neon.TextDim;
        _state.BackColor = Color.Transparent;
        _state.Font = Neon.Body(8.5f);
        flow.Controls.Add(_state);
        left.Controls.Add(flow);

        var right = new GridPanel { Dock = DockStyle.Fill, Padding = new Padding(6, 16, 18, 12) };
        _list.Columns.Add("Would remove", 140);
        _list.Columns.Add("Item", 350);
        _list.Columns.Add("Est. size", 100);
        _list.Columns.Add("Why", 360);
        right.Controls.Add(_list);
        right.Controls.Add(new Label { Dock = DockStyle.Top, Height = 28, Text = Neon.Track("Dry run of these rules"), ForeColor = Neon.Cyan, BackColor = Color.Transparent, Font = Neon.Body(8f) });

        Controls.Add(right);
        Controls.Add(left);

        _preview.Click += async (_, _) => await PreviewAsync();
        _save.Click += (_, _) => Save();
        ShowState();
    }

    private PolicySettings Current()
    {
        var p = _ctx.Settings.Policy;
        return new PolicySettings
        {
            Enabled = _enabled.Checked,
            Mode = _daily.Checked ? PolicyMode.Daily : PolicyMode.EveryHours,
            DailyTime = _time.Text.Trim(),
            IntervalHours = (int)_hours.Value,
            Rules = new CleanupOptions
            {
                RemoveStoppedContainers = _containers.Checked,
                StoppedContainerMinDays = (int)_containerDays.Value,
                RemoveDanglingImages = _dangling.Checked,
                RemoveOldUnusedImages = _oldImages.Checked,
                UnusedImageMinDays = (int)_imageDays.Value,
                TrimBuildCache = _cache.Checked,
                BuildCacheCapGb = (double)_cacheGb.Value,
            },
            EnabledAt = p.EnabledAt,
            LastRun = p.LastRun,
            LastAttempt = p.LastAttempt,
            LastResult = p.LastResult,
        };
    }

    private void ShowState()
    {
        var p = _ctx.Settings.Policy;
        var next = PolicySchedule.NextRun(p, DateTimeOffset.Now);
        _state.Text =
            $"Status: {(p.Enabled ? "ON" : "off")}\n" +
            $"Next run: {(next is { } n ? n.LocalDateTime.ToString("ddd yyyy-MM-dd HH:mm") : "—")}\n" +
            $"Last run: {(p.LastRun is { } l ? l.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "never")}\n" +
            $"Last result: {p.LastResult ?? "—"}";
    }

    private async Task PreviewAsync()
    {
        if (_ctx.LastSnapshot?.Engine.State is { } st && st != EngineState.Running)
        {
            _state.Text = $"Engine is {st}; a dry run needs a running engine.";
            return;
        }
        _preview.Enabled = false;
        UseWaitCursor = true;
        try
        {
            var input = await _ctx.InputBuilder.BuildAsync(_ctx.Settings.ExtraComposeFiles);
            var plan = CleanupPlanner.Plan(input, Current().Rules, _ctx.Settings.ProtectedImages);
            CleanupExecutor.LogDryRun(_ctx.Log, plan);
            _list.BeginUpdate();
            _list.Items.Clear();
            foreach (var i in plan.Items)
            {
                var row = new ListViewItem(i.Kind.ToString());
                row.SubItems.Add(i.Display);
                row.SubItems.Add(i.EstimatedBytes > 0 ? ByteSize.Format(i.EstimatedBytes) : "—");
                row.SubItems.Add(i.Reason);
                _list.Items.Add(row);
            }
            _list.EndUpdate();
            _state.Text = $"Dry run: {plan.Items.Count} item(s), est. up to {ByteSize.FormatGb(plan.EstimatedBytes)}; {plan.Protected.Count} protected. Logged.";
        }
        catch (Exception ex) when (ex is DockerQueryException or InvalidOperationException)
        {
            _state.Text = "Dry run failed: " + ex.Message;
        }
        finally
        {
            _preview.Enabled = true;
            UseWaitCursor = false;
        }
    }

    private void Save()
    {
        var p = Current();
        var errors = p.Validate();
        if (errors.Count > 0) { _state.Text = string.Join("\n", errors); _state.ForeColor = Neon.Red; return; }

        var wasOn = _ctx.Settings.Policy.Enabled;
        if (p.Enabled && !wasOn)
        {
            var ok = ConfirmDialog.Ask(this, "Turn on scheduled cleanup",
                "DockWarden will remove these without asking, on this schedule. Volumes are never included; shrinking always asks.",
                p.Describe().Replace(": ", Environment.NewLine + Environment.NewLine, StringComparison.Ordinal).Replace(", ", Environment.NewLine),
                "Turn it on", Neon.Orange);
            if (!ok) return;
            p.EnabledAt = DateTimeOffset.Now;
            p.LastAttempt = null;
        }
        if (!p.Enabled) p.EnabledAt = null;

        _ctx.Settings.Policy = p;
        _ctx.SaveSettings();
        _ctx.Log.Info("policy", p.Enabled ? "Scheduled cleanup ON: " + p.Describe() : "Scheduled cleanup off");
        _state.ForeColor = Neon.TextDim;
        ShowState();
    }

    private static RadioButton Radio(string t) => new() { Text = t, AutoSize = true, ForeColor = Neon.Text, BackColor = Color.Transparent, Margin = new Padding(0, 6, 4, 6) };
    private static CheckBox Check(string t) => new() { Text = t, AutoSize = true, ForeColor = Neon.Text, BackColor = Color.Transparent, Margin = new Padding(0, 6, 4, 6) };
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
