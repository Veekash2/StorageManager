using DockWarden.App.Theme;
using DockWarden.Core.Cleanup;
using DockWarden.Core.Docker;
using DockWarden.Core.Util;

namespace DockWarden.App;

/// <summary>
/// Manual volume removal. Every row starts unticked; in-use and allow-listed rows cannot be ticked;
/// the confirmation names every volume; named volumes need a typed confirmation. Each is re-checked before removal.
/// </summary>
internal sealed class VolumesForm : Form
{
    private readonly TrayContext _ctx;
    private readonly NeonListView _list = new() { Dock = DockStyle.Fill, ShowChecks = true };
    private readonly NeonButton _reload = new() { Text = "Reload", Width = 120 };
    private readonly NeonButton _tickAnon = new() { Text = "Tick unmounted anonymous", Width = 270 };
    private readonly NeonButton _untick = new() { Text = "Untick all", Width = 140, Accent = Neon.TextDim };
    private readonly NeonButton _remove = new() { Text = "Remove ticked…", Width = 200, Accent = Neon.Red, Enabled = false };
    private readonly Label _summary = new();
    private readonly Label _status = new();
    private bool _busy;

    public VolumesForm(TrayContext ctx, bool autoLoad = true)
    {
        _ctx = ctx;
        Text = "DockWarden: Volumes";
        BackColor = Neon.Void;
        ForeColor = Neon.Text;
        Font = Neon.Body();
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1240, 760);
        MinimumSize = new Size(900, 500);
        Neon.UseDarkTitleBar(this);

        var root = new GridPanel { Dock = DockStyle.Fill, Padding = new Padding(18, 12, 18, 12) };
        var header = new Label
        {
            Dock = DockStyle.Top, Height = 58, BackColor = Color.Transparent, ForeColor = Neon.Orange, Font = Neon.Body(9.5f),
            Text = "Volumes hold data (your Postgres lives here). Nothing is selected for you and nothing here runs on a schedule.\n" +
                   "Mounted and allow-listed volumes can't be ticked. Removal is permanent.",
        };
        _summary.Dock = DockStyle.Top;
        _summary.Height = 36;
        _summary.Font = Neon.Light(12f);
        _summary.ForeColor = Neon.Cyan;
        _summary.BackColor = Color.Transparent;

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 46, BackColor = Color.Transparent };
        buttons.Controls.AddRange([_reload, _tickAnon, _untick, _remove]);

        _status.Dock = DockStyle.Bottom;
        _status.Height = 26;
        _status.ForeColor = Neon.TextDim;
        _status.BackColor = Color.Transparent;
        _status.Font = Neon.Body(8.5f);

        _list.Columns.Add("Volume", 420);
        _list.Columns.Add("Size", 100);
        _list.Columns.Add("Origin", 170);
        _list.Columns.Add("Status", 110);
        _list.Columns.Add("Details", 420);
        _list.CanCheck = item => item.Tag is VolumeRow { Verdict: VolumeVerdict.Removable };
        _list.ChecksChanged += UpdateSelection;

        var listHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0, 6, 0, 6), BackColor = Color.Transparent };
        listHost.Controls.Add(_list);
        root.Controls.Add(listHost);
        root.Controls.Add(buttons);
        root.Controls.Add(_summary);
        root.Controls.Add(header);
        root.Controls.Add(_status);
        Controls.Add(root);

        _reload.Click += async (_, _) => await LoadAsync();
        _tickAnon.Click += (_, _) =>
        {
            foreach (ListViewItem i in _list.Items)
                if (i.Tag is VolumeRow { Verdict: VolumeVerdict.Removable, Volume.IsAnonymous: true }) _list.SetRowChecked(i, true);
        };
        _untick.Click += (_, _) => _list.ClearChecks();
        _remove.Click += async (_, _) => await RemoveAsync();
        if (autoLoad) Shown += async (_, _) => await LoadAsync();
        FormClosing += (_, e) => { if (_busy) { e.Cancel = true; _status.Text = "Removal in progress…"; } };
    }

    public async Task LoadAsync()
    {
        SetBusy(true, "Reading volumes (docker system df -v can take a while)…");
        try
        {
            var volumesTask = _ctx.Docker.GetVolumesAsync();
            var containersTask = _ctx.Docker.GetContainersAsync();
            await Task.WhenAll(volumesTask, containersTask);
            var compose = await _ctx.InputBuilder.DiscoverComposeAsync(containersTask.Result, _ctx.Settings.ExtraComposeFiles, CancellationToken.None);
            var rows = VolumeReview.Review(volumesTask.Result, containersTask.Result, _ctx.Settings.ProtectedVolumes, compose);
            Fill(rows);
            _status.Text = $"Loaded {rows.Count} volumes at {DateTime.Now:HH:mm:ss}.";
        }
        catch (Exception ex) when (ex is DockerQueryException or System.Text.Json.JsonException)
        {
            _status.Text = "Could not read volumes: " + ex.Message;
            _ctx.Log.Problem("volumes", "Could not read volumes", ex.Message);
        }
        finally { SetBusy(false); }
    }

    private void Fill(IReadOnlyList<VolumeRow> rows)
    {
        _list.ClearChecks();
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var r in rows)
        {
            var item = new ListViewItem(r.Volume.Name) { Tag = r };
            item.SubItems.Add(new ListViewItem.ListViewSubItem(item, ByteSize.Format(r.Volume.SizeBytes)) { Tag = r.Volume.SizeBytes });
            item.SubItems.Add(r.Volume.Origin);
            item.SubItems.Add(r.Verdict switch
            {
                VolumeVerdict.InUse => "in use",
                VolumeVerdict.Protected => "protected",
                _ => "removable",
            }).ForeColor = r.Verdict switch
            {
                VolumeVerdict.InUse => Neon.Green,
                VolumeVerdict.Protected => Neon.Cyan,
                _ => r.Warn ? Neon.Orange : Neon.Text,
            };
            item.SubItems.Add(r.Reason).ForeColor = r.Warn ? Neon.Orange : Neon.TextDim;
            if (r.Verdict != VolumeVerdict.Removable) item.ForeColor = Neon.TextDim;
            item.ToolTipText = string.Join(Environment.NewLine, r.Volume.Labels.Select(kv => $"{kv.Key}={kv.Value}"));
            _list.Items.Add(item);
        }
        _list.EndUpdate();

        var removable = rows.Where(r => r.Verdict == VolumeVerdict.Removable).ToList();
        _summary.Text = $"{rows.Count} volumes · {ByteSize.FormatGb(rows.Sum(r => r.Volume.SizeBytes))} total · " +
                        $"{removable.Count} not mounted ({ByteSize.FormatGb(removable.Sum(r => r.Volume.SizeBytes))})";
        UpdateSelection();
    }

    private IReadOnlyList<VolumeRow> Ticked() => _list.CheckedRows.Select(i => (VolumeRow)i.Tag!).ToList();

    private void UpdateSelection()
    {
        var t = Ticked();
        _remove.Enabled = !_busy && t.Count > 0;
        _remove.Text = t.Count > 0 ? $"Remove {t.Count} ({ByteSize.FormatGb(t.Sum(r => r.Volume.SizeBytes))})…" : "Remove ticked…";
        _remove.Invalidate();
    }

    private async Task RemoveAsync()
    {
        var ticked = Ticked();
        if (ticked.Count == 0) return;
        var named = ticked.Count(r => !r.Volume.IsAnonymous);
        var details = string.Join(Environment.NewLine, ticked.Select(r =>
            $"{ByteSize.Format(r.Volume.SizeBytes),10}  {r.Volume.Origin,-22} {r.Volume.Name}{(r.Warn ? "   ⚠ " + r.Reason : "")}"));
        var ok = ConfirmDialog.Ask(this, "Remove volumes",
            $"Permanently delete {ticked.Count} volume(s), {ByteSize.FormatGb(ticked.Sum(r => r.Volume.SizeBytes))}? This cannot be undone." +
            (named > 0 ? $"\n{named} of them are NAMED volumes that may hold real data." : ""),
            details, $"Delete {ticked.Count} volume(s)", Neon.Red,
            requiredWord: named > 0 ? "DELETE" : null);
        if (!ok) { _status.Text = "Cancelled. Nothing was removed."; return; }
        if (_ctx.InMaintenance) { _status.Text = "Another operation is running. Try again when it finishes."; return; }

        SetBusy(true, "Removing…");
        _ctx.BeginMaintenance();
        try
        {
            var progress = new Progress<string>(s => _status.Text = s);
            var outcomes = await _ctx.VolumeRemover.RemoveAsync(ticked.Select(r => r.Volume).ToList(), _ctx.Settings.ProtectedVolumes, progress);
            var removed = outcomes.Where(o => o.Status == OutcomeStatus.Removed).ToList();
            _status.Text = $"{removed.Count} removed (~{ByteSize.FormatGb(removed.Sum(o => o.SizeBytes))}), " +
                           $"{outcomes.Count(o => o.Status == OutcomeStatus.Skipped)} skipped, {outcomes.Count(o => o.Status == OutcomeStatus.Failed)} failed. See the cleanup log.";
        }
        catch (Exception ex) when (ex is DockerQueryException or InvalidOperationException)
        {
            _status.Text = "Stopped: " + ex.Message;
            _ctx.Log.Problem("volumes", "Volume removal stopped", ex.Message);
        }
        finally
        {
            _ctx.EndMaintenance();
            SetBusy(false);
            _ = _ctx.RefreshAsync();
        }
        var keepStatus = _status.Text;
        await LoadAsync();
        _status.Text = keepStatus;
    }

    private void SetBusy(bool busy, string? text = null)
    {
        _busy = busy;
        _reload.Enabled = _tickAnon.Enabled = _untick.Enabled = !busy;
        UseWaitCursor = busy;
        if (text is not null) _status.Text = text;
        UpdateSelection();
    }
}
