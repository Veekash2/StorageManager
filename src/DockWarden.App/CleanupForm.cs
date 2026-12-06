using DockWarden.App.Theme;
using DockWarden.Core.Cleanup;
using DockWarden.Core.Docker;
using DockWarden.Core.Util;

namespace DockWarden.App;

/// <summary>
/// Manual cleanup. "Preview" builds a dry-run plan and logs it. "Execute" runs that same plan after a confirmation,
/// and is disabled until there is a preview for the current options. Volumes are not part of this window.
/// </summary>
internal sealed class CleanupForm : Form
{
    private readonly TrayContext _ctx;
    private readonly CheckBox _containers = Check("Stopped containers older than");
    private readonly NumericUpDown _containerDays = Num(0, 3650);
    private readonly CheckBox _dangling = Check("Dangling images");
    private readonly CheckBox _oldImages = Check("Unused images older than");
    private readonly NumericUpDown _imageDays = Num(0, 3650);
    private readonly CheckBox _cache = Check("Trim build cache to");
    private readonly NumericUpDown _cacheGb = Num(0, 2000);
    private readonly NeonButton _preview = new() { Text = "Preview (dry run)", Width = 260 };
    private readonly NeonButton _execute = new() { Text = "Execute plan…", Width = 260, Accent = Neon.Orange, Enabled = false };
    private readonly Label _status = new();
    private readonly Label _summary = new();
    private readonly TabStripBar _tabs = new() { Dock = DockStyle.Top };
    private readonly Panel _listHost = new() { Dock = DockStyle.Fill, BackColor = Neon.Void };
    private readonly NeonListView _remove = new() { Dock = DockStyle.Fill };
    private readonly NeonListView _kept = new() { Dock = DockStyle.Fill };
    private CleanupPlan? _plan;
    private bool _busy;

    public CleanupForm(TrayContext ctx)
    {
        _ctx = ctx;
        Text = "DockWarden: Cleanup";
        BackColor = Neon.Void;
        ForeColor = Neon.Text;
        Font = Neon.Body();
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1280, 780);
        MinimumSize = new Size(1000, 560);
        Neon.UseDarkTitleBar(this);

        var o = _ctx.Settings.Cleanup;
        _containers.Checked = o.RemoveStoppedContainers;
        _containerDays.Value = o.StoppedContainerMinDays;
        _dangling.Checked = o.RemoveDanglingImages;
        _oldImages.Checked = o.RemoveOldUnusedImages;
        _imageDays.Value = o.UnusedImageMinDays;
        _cache.Checked = o.TrimBuildCache;
        _cacheGb.Value = (decimal)o.BuildCacheCapGb;

        BuildLayout();

        foreach (var c in new Control[] { _containers, _containerDays, _dangling, _oldImages, _imageDays, _cache, _cacheGb })
        {
            if (c is CheckBox cb) cb.CheckedChanged += (_, _) => Invalidated_();
            if (c is NumericUpDown n) n.ValueChanged += (_, _) => Invalidated_();
        }
        _preview.Click += async (_, _) => await PreviewAsync();
        _execute.Click += async (_, _) => await ExecuteAsync();
        FormClosing += (_, e) =>
        {
            if (!_busy) return;
            e.Cancel = true;
            _status.Text = "Cleanup is running. Wait for it to finish before closing.";
        };
    }

    private void BuildLayout()
    {
        // Left: options and actions
        var left = new GridPanel { Dock = DockStyle.Left, Width = 350, Padding = new Padding(18, 16, 14, 16) };
        var flow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = Color.Transparent,
        };
        flow.Controls.Add(Caption("Rules"));
        flow.Controls.Add(Pair(_containers, _containerDays, "days"));
        flow.Controls.Add(_dangling);
        flow.Controls.Add(Pair(_oldImages, _imageDays, "days"));
        flow.Controls.Add(Pair(_cache, _cacheGb, "GB"));
        flow.Controls.Add(new Label
        {
            AutoSize = false, Width = 280, Height = 96, ForeColor = Neon.TextDim, BackColor = Color.Transparent, Font = Neon.Body(8.5f),
            Text = "Never touched: running containers, compose projects that are running or defined, images any " +
                   "remaining container uses, allow-listed images, and volumes (separate Volumes window).",
        });
        flow.Controls.Add(_preview);
        flow.Controls.Add(_execute);
        _status.AutoSize = false;
        _status.Width = 280;
        _status.Height = 200;
        _status.ForeColor = Neon.TextDim;
        _status.BackColor = Color.Transparent;
        _status.Font = Neon.Body(8.5f);
        _status.Padding = new Padding(0, 10, 0, 0);
        _status.Text = "Set the rules, then Preview. Nothing is removed until you Execute and confirm.";
        flow.Controls.Add(_status);
        left.Controls.Add(flow);

        // Right: plan
        var right = new GridPanel { Dock = DockStyle.Fill, Padding = new Padding(8, 12, 18, 12) };
        _summary.Dock = DockStyle.Top;
        _summary.Height = 52;
        _summary.Font = Neon.Light(13f);
        _summary.ForeColor = Neon.Cyan;
        _summary.BackColor = Color.Transparent;
        _summary.Text = Neon.Track("No preview yet");
        _summary.TextAlign = ContentAlignment.MiddleLeft;

        _tabs.SetTabs("Will remove", "Protected / kept");
        _tabs.SelectedChanged += i => { _listHost.Controls.Clear(); _listHost.Controls.Add(i == 0 ? _remove : _kept); };
        _listHost.Controls.Add(_remove);

        _remove.Columns.Add("Kind", 100);
        _remove.Columns.Add("Item", 380);
        _remove.Columns.Add("Est. size", 100);
        _remove.Columns.Add("Why", 300);
        _remove.Columns.Add("Result", 260);
        _remove.Columns.Add("Command", 400);

        _kept.Columns.Add("Kind", 100);
        _kept.Columns.Add("Item", 420);
        _kept.Columns.Add("Kept because", 500);

        right.Controls.Add(_listHost);
        right.Controls.Add(_tabs);
        right.Controls.Add(_summary);

        Controls.Add(right);
        Controls.Add(left);
    }

    private CleanupOptions CurrentOptions() => new()
    {
        RemoveStoppedContainers = _containers.Checked,
        StoppedContainerMinDays = (int)_containerDays.Value,
        RemoveDanglingImages = _dangling.Checked,
        RemoveOldUnusedImages = _oldImages.Checked,
        UnusedImageMinDays = (int)_imageDays.Value,
        TrimBuildCache = _cache.Checked,
        BuildCacheCapGb = (double)_cacheGb.Value,
    };

    private void Invalidated_()
    {
        if (_plan is null) return;
        _plan = null;
        _execute.Enabled = false;
        _status.Text = "Rules changed. Preview again before executing.";
    }

    public async Task PreviewAsync()
    {
        if (_ctx.LastSnapshot?.Engine.State is { } st && st != EngineState.Running)
        {
            _status.Text = $"Docker engine is {st}. Cleanup needs a running engine.";
            return;
        }
        SetBusy(true, "Reading containers, images, compose projects…");
        try
        {
            var options = CurrentOptions();
            _ctx.Settings.Cleanup = options.Clone();
            _ctx.SaveSettings();

            var input = await _ctx.InputBuilder.BuildAsync(_ctx.Settings.ExtraComposeFiles);
            _plan = CleanupPlanner.Plan(input, options, _ctx.Settings.ProtectedImages);
            CleanupExecutor.LogDryRun(_ctx.Log, _plan);
            ShowPlan(_plan);
            _status.Text = _plan.Items.Count == 0
                ? "Nothing matches these rules."
                : $"Dry run logged to cleanup-{DateTime.Now:yyyyMMdd}.log. Review the list, then Execute.";
        }
        catch (Exception ex) when (ex is DockerQueryException or InvalidOperationException or System.Text.Json.JsonException)
        {
            _plan = null;
            _status.Text = "Preview failed: " + ex.Message;
            _ctx.Log.Problem("cleanup", "Preview failed", ex.Message);
        }
        finally
        {
            SetBusy(false);
            _execute.Enabled = _plan is { Items.Count: > 0 };
        }
    }

    private void ShowPlan(CleanupPlan plan)
    {
        _remove.BeginUpdate();
        _remove.Items.Clear();
        foreach (var i in plan.Items)
        {
            var row = new ListViewItem(i.Kind.ToString()) { Tag = i };
            row.SubItems.Add(i.Display);
            row.SubItems.Add(new ListViewItem.ListViewSubItem(row, i.EstimatedBytes > 0 ? ByteSize.Format(i.EstimatedBytes) : "—") { Tag = i.EstimatedBytes });
            row.SubItems.Add(i.Reason);
            row.SubItems.Add("pending").ForeColor = Neon.TextDim;
            row.SubItems.Add(i.Command).ForeColor = Neon.TextDim;
            row.ToolTipText = i.Command;
            _remove.Items.Add(row);
        }
        _remove.EndUpdate();

        _kept.BeginUpdate();
        _kept.Items.Clear();
        foreach (var p in plan.Protected)
        {
            var row = new ListViewItem(p.Kind.ToString());
            row.SubItems.Add(p.Display);
            row.SubItems.Add(p.Reason).ForeColor = Neon.Green;
            _kept.Items.Add(row);
        }
        _kept.EndUpdate();

        _tabs.SetBadge(0, $"[{plan.Items.Count}]");
        _tabs.SetBadge(1, $"[{plan.Protected.Count}]");
        _summary.Text = Neon.Track("Dry run") + $"   {plan.Count(CleanupKind.Container)} containers · {plan.Count(CleanupKind.Image)} images · " +
                        $"{(plan.Count(CleanupKind.BuildCache) > 0 ? "build cache trim" : "no cache trim")} · est. up to {ByteSize.FormatGb(plan.EstimatedBytes)}";
        _summary.ForeColor = Neon.Cyan;
    }

    private async Task ExecuteAsync()
    {
        if (_plan is not { Items.Count: > 0 } plan) return;
        var details = string.Join(Environment.NewLine, plan.Items.Select(i => $"{i.Kind,-10} {i.Display}   [{i.Reason}]"));
        var ok = ConfirmDialog.Ask(this, "Execute cleanup",
            $"Remove {plan.Count(CleanupKind.Container)} container(s), {plan.Count(CleanupKind.Image)} image(s)" +
            $"{(plan.Count(CleanupKind.BuildCache) > 0 ? " and trim the build cache" : "")}? Est. up to {ByteSize.FormatGb(plan.EstimatedBytes)}.\n" +
            "Each item is re-checked first. Volumes are not touched. The vhdx file shrinks only with Shrink disk.",
            details, "Remove these", Neon.Orange);
        if (!ok) { _status.Text = "Cancelled. Nothing was removed."; return; }
        if (_ctx.InMaintenance) { _status.Text = "Another operation (shrink, repair or scheduled cleanup) is running. Try again when it finishes."; return; }

        SetBusy(true, "Executing…");
        _ctx.BeginMaintenance();
        try
        {
            var progress = new Progress<string>(s => _status.Text = s);
            var run = await _ctx.Executor.ExecuteAsync(plan, ct => _ctx.InputBuilder.BuildAsync(_ctx.Settings.ExtraComposeFiles, ct),
                _ctx.Settings.ProtectedImages, progress);

            var byItem = run.Outcomes.ToDictionary(o => o.Item);
            foreach (ListViewItem row in _remove.Items)
            {
                if (row.Tag is not CleanupItem item || !byItem.TryGetValue(item, out var outcome)) continue;
                row.SubItems[4].Text = outcome.Message;
                row.SubItems[4].ForeColor = outcome.Status switch
                {
                    OutcomeStatus.Removed => Neon.Green,
                    OutcomeStatus.Skipped => Neon.Amber,
                    _ => Neon.Red,
                };
            }
            _remove.Invalidate();
            _summary.Text = Neon.Track("Done") + $"   {run.Removed} removed · {run.Skipped} skipped · {run.Failed} failed · " +
                            $"recovered {(run.RecoveredBytes is { } r ? ByteSize.FormatGb(r) : "?")} inside the vhdx";
            _summary.ForeColor = run.Failed > 0 ? Neon.Orange : Neon.Green;
            _status.Text = "Logged to the cleanup log. Run Shrink disk (stage 3) to give the space back to Windows.";
            _plan = null;
        }
        catch (Exception ex) when (ex is DockerQueryException or InvalidOperationException)
        {
            _status.Text = "Cleanup stopped: " + ex.Message;
            _ctx.Log.Problem("cleanup", "Execute stopped", ex.Message);
        }
        finally
        {
            _ctx.EndMaintenance();
            SetBusy(false);
            _execute.Enabled = false;
            _ = _ctx.RefreshAsync();
        }
    }

    private void SetBusy(bool busy, string? text = null)
    {
        _busy = busy;
        _preview.Enabled = !busy;
        if (busy) _execute.Enabled = false;
        UseWaitCursor = busy;
        if (text is not null) _status.Text = text;
    }

    private static CheckBox Check(string text) => new()
    {
        Text = text, AutoSize = true, ForeColor = Neon.Text, BackColor = Color.Transparent, Margin = new Padding(0, 6, 4, 6),
    };

    private static NumericUpDown Num(int min, int max) => new()
    {
        Minimum = min, Maximum = max, Width = 64, BackColor = Neon.Surface, ForeColor = Neon.Cyan, BorderStyle = BorderStyle.FixedSingle,
    };

    private static Control Pair(CheckBox box, NumericUpDown num, string unit)
    {
        var p = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Color.Transparent, Margin = new Padding(0) };
        p.Controls.Add(box);
        p.Controls.Add(num);
        p.Controls.Add(new Label { Text = unit, AutoSize = true, ForeColor = Neon.TextDim, BackColor = Color.Transparent, Margin = new Padding(4, 8, 0, 0) });
        return p;
    }

    private static Label Caption(string text) => new()
    {
        Text = Neon.Track(text), AutoSize = true, ForeColor = Neon.Cyan, BackColor = Color.Transparent,
        Font = Neon.Body(8f), Margin = new Padding(0, 0, 0, 8),
    };
}
