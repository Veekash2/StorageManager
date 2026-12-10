using DockWarden.App.Theme;
using DockWarden.Core.Memory;
using DockWarden.Core.Util;

namespace DockWarden.App.Memory;

/// <summary>
/// What is using RAM, by app, refreshed every 2 s. Every action asks first and is logged:
/// trim (nothing closes), close (like clicking X), end (forced, type END), clear cached (admin) and free WSL cache.
/// Windows processes, services, the WSL VM and DockWarden itself are never offered for close/end.
/// </summary>
internal sealed class MemoryForm : Form
{
    private readonly TrayContext _ctx;
    private readonly StatTile _inUse = Tile("In use");
    private readonly StatTile _avail = Tile("Available");
    private readonly StatTile _cached = Tile("Cached");
    private readonly StatTile _compressed = Tile("Compressed");
    private readonly StatTile _commit = Tile("Committed");
    private readonly StatTile _wsl = Tile("Docker / WSL VM");
    private readonly NeonListView _list = new() { Dock = DockStyle.Fill, MultiSelect = true };
    private readonly NeonButton _trimSel = Button("Trim selected", 170, Neon.Cyan);
    private readonly NeonButton _trimAll = Button("Trim all…", 140, Neon.Cyan);
    private readonly NeonButton _close = Button("Close app…", 150, Neon.Orange);
    private readonly NeonButton _end = Button("End app…", 130, Neon.Red);
    private readonly NeonButton _purge = Button("Clear cache…", 160, Neon.Orange);
    private readonly NeonButton _wslDrop = Button("Free WSL RAM…", 170, Neon.Orange);
    private readonly NeonButton _wslLimits = Button("WSL limits…", 150, Neon.TextDim);
    private readonly Label _status = new() { Dock = DockStyle.Bottom, Height = 46, ForeColor = Neon.TextDim, BackColor = Neon.Void, Font = Neon.Body(8.75f), Padding = new Padding(18, 4, 18, 4) };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 2000 };
    private IReadOnlyList<AppMem> _rows = [];
    private SystemMem? _sys;
    private bool _busy, _refreshing;

    public MemoryForm(TrayContext ctx)
    {
        _ctx = ctx;
        Text = "DockWarden: Memory (what's using RAM)";
        BackColor = Neon.Void;
        ForeColor = Neon.Text;
        Font = Neon.Body();
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1240, 780);
        MinimumSize = new Size(1000, 560);
        Neon.UseDarkTitleBar(this);

        var tiles = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 112, Padding = new Padding(12, 8, 12, 0), BackColor = Color.Transparent, WrapContents = false };
        tiles.Controls.AddRange([_inUse, _avail, _cached, _compressed, _commit, _wsl]);
        var top = new GridPanel { Dock = DockStyle.Top, Height = 112 };
        top.Controls.Add(tiles);

        _list.Columns.Add("App", 260);
        _list.Columns.Add("Processes", 110);
        _list.Columns.Add("In RAM", 110);
        _list.Columns.Add("Committed", 110);
        _list.Columns.Add("Note", 420);
        var listHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(18, 6, 18, 6), BackColor = Neon.Void };
        listHost.Controls.Add(_list);

        var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 56, Padding = new Padding(14, 8, 14, 6), BackColor = Neon.Surface, WrapContents = false };
        bar.Controls.AddRange([_trimSel, _trimAll, _close, _end, _purge, _wslDrop, _wslLimits]);

        Controls.Add(listHost);
        Controls.Add(top);
        Controls.Add(bar);
        Controls.Add(_status);
        _status.Text = "Clear cache needs one admin prompt. In RAM = working set (physical memory now). Committed = memory the app has reserved (RAM or page file). " +
                       "Trimming only moves memory out of RAM until it is needed again; nothing closes.";

        _trimSel.Click += async (_, _) => await TrimAsync(Selected().Where(a => a.CanTrim).ToList(), "selected");
        _trimAll.Click += async (_, _) => await TrimAsync(_rows.Where(a => a.CanTrim && a.Kind == AppKind.Normal).ToList(), "all");
        _close.Click += async (_, _) => await CloseAsync();
        _end.Click += async (_, _) => await EndAsync();
        _purge.Click += async (_, _) => await PurgeAsync();
        _wslDrop.Click += async (_, _) => await WslDropAsync();
        _wslLimits.Click += (_, _) => _ctx.ShowWslConfig();
        _list.SelectedIndexChanged += (_, _) => UpdateButtons();
        _timer.Tick += async (_, _) => await RefreshAsync();
        Shown += async (_, _) => { await RefreshAsync(); _timer.Start(); };
        FormClosed += (_, _) => { _timer.Stop(); _timer.Dispose(); };
        FormClosing += (_, e) => { if (_busy) { e.Cancel = true; Status("Working… wait for it to finish.", Neon.Amber); } };
        UpdateButtons();
    }

    public async Task RefreshAsync()
    {
        if (_refreshing || _busy) return;
        _refreshing = true;
        try
        {
            var (sys, rows) = await Task.Run(() =>
            {
                var procs = MemoryOps.ReadProcesses();
                return (MemoryOps.ReadSystem(procs), MemoryGrouping.Group(procs, Environment.ProcessId));
            });
            if (IsDisposed) return;
            _sys = sys;
            _rows = rows;
            ShowTiles(sys, rows);
            ShowRows(rows);
        }
        finally { _refreshing = false; }
    }

    private void ShowTiles(SystemMem s, IReadOnlyList<AppMem> rows)
    {
        _inUse.Value = ByteSize.FormatGb(s.InUse);
        _inUse.Sub = $"{s.InUsePercent:0}% of {ByteSize.FormatGb(s.Total)}";
        _inUse.Accent = s.InUsePercent >= 90 ? Neon.Red : s.InUsePercent >= 75 ? Neon.Amber : Neon.Green;
        _avail.Value = ByteSize.FormatGb(s.Available);
        _avail.Sub = "free + reusable cache";
        _cached.Value = ByteSize.FormatGb(s.Cached);
        _cached.Sub = "file cache; given up on demand";
        _compressed.Value = ByteSize.FormatGb(s.Compressed);
        _compressed.Sub = "Memory Compression store";
        _commit.Value = ByteSize.FormatGb(s.CommitTotal);
        _commit.Sub = $"of {ByteSize.FormatGb(s.CommitLimit)} limit";
        _commit.Accent = s.CommitLimit > 0 && s.CommitTotal > s.CommitLimit * 0.9 ? Neon.Red : Neon.Cyan;
        var vm = rows.Where(r => r.Kind == AppKind.WslVm).Sum(r => r.WorkingSet);
        _wsl.Value = vm > 0 ? ByteSize.FormatGb(vm) : "off";
        _wsl.Sub = vm > 0 ? "VmmemWSL in RAM" : "WSL isn't running";
        _wsl.Accent = Neon.Orange;
    }

    private void ShowRows(IReadOnlyList<AppMem> rows)
    {
        var selected = Selected().Select(Key).ToHashSet();
        var topKey = _list.TopItem?.Tag is AppMem t ? Key(t) : null;
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var a in rows)
        {
            var item = new ListViewItem(a.Name) { Tag = a, UseItemStyleForSubItems = true };
            item.ForeColor = a.Kind switch
            {
                AppKind.WslVm => Neon.Orange,
                AppKind.Protected or AppKind.Compression or AppKind.Self => Neon.TextDim,
                _ => Neon.Text,
            };
            item.SubItems.Add(new ListViewItem.ListViewSubItem(item, a.Count.ToString()) { Tag = a.Count });
            item.SubItems.Add(new ListViewItem.ListViewSubItem(item, ByteSize.Format(a.WorkingSet)) { Tag = a.WorkingSet });
            item.SubItems.Add(new ListViewItem.ListViewSubItem(item, ByteSize.Format(a.Private)) { Tag = a.Private });
            item.SubItems.Add(a.Note);
            item.ToolTipText = $"{a.Name}: {a.Count} process(es), PIDs {string.Join(", ", a.Pids.Take(20))}{(a.Count > 20 ? "…" : "")}";
            _list.Items.Add(item);
            if (selected.Contains(Key(a))) item.Selected = true;
        }
        if (_list.ListViewItemSorter is not null) _list.Sort();
        if (topKey is not null)
        {
            var again = _list.Items.Cast<ListViewItem>().FirstOrDefault(i => i.Tag is AppMem m && Key(m) == topKey);
            if (again is not null) _list.TopItem = again;
        }
        _list.EndUpdate();
        UpdateButtons();
    }

    private static string Key(AppMem a) => a.Kind + "|" + a.Name.ToLowerInvariant();

    private List<AppMem> Selected() => _list.SelectedItems.Cast<ListViewItem>().Select(i => (AppMem)i.Tag!).ToList();

    private void UpdateButtons()
    {
        var sel = Selected();
        _trimSel.Enabled = !_busy && sel.Any(a => a.CanTrim);
        _close.Enabled = _end.Enabled = !_busy && sel.Any(a => a.CanClose);
        _trimAll.Enabled = _purge.Enabled = _wslDrop.Enabled = !_busy;
        foreach (var b in new[] { _trimSel, _trimAll, _close, _end, _purge, _wslDrop }) b.Invalidate();
    }

    private void SetBusy(bool on)
    {
        _busy = on;
        UseWaitCursor = on;
        UpdateButtons();
    }

    private void Status(string text, Color color)
    {
        _status.ForeColor = color;
        _status.Text = text;
    }

    private static string Describe(IEnumerable<AppMem> apps) =>
        string.Join(Environment.NewLine, apps.Select(a => $"{a.Name,-36} {a.Count,4} process(es)   {ByteSize.Format(a.WorkingSet),10} in RAM"));

    // ---------- actions ----------

    private async Task TrimAsync(List<AppMem> apps, string scope)
    {
        if (apps.Count == 0) return;
        if (!ConfirmDialog.Ask(this, "Trim memory",
                $"Trim {apps.Count} app(s)? Nothing closes. Windows moves their memory out of RAM; it comes back (and may feel slower for a moment) when the app uses it again.",
                Describe(apps), "Trim", Neon.Cyan)) return;
        SetBusy(true);
        try
        {
            var pids = apps.SelectMany(a => a.Pids).ToList();
            var r = await Task.Run(() => MemoryOps.Trim(pids));
            var msg = $"MEMORY TRIM ({scope}): {apps.Count} app(s), {r.Trimmed} processes trimmed, {r.Denied} not allowed; " +
                      $"in RAM {ByteSize.Format(r.Before)} -> {ByteSize.Format(r.After)} (freed {ByteSize.Format(r.Freed)})";
            _ctx.Log.Cleanup(msg + " | " + string.Join(", ", apps.Select(a => a.Name)));
            Status($"Trimmed: freed {ByteSize.Format(r.Freed)} of RAM from {r.Trimmed} processes" +
                   (r.Denied > 0 ? $" ({r.Denied} need admin or are protected)." : ".") + " Logged.", Neon.Green);
        }
        finally { SetBusy(false); await RefreshAsync(); }
    }

    private async Task CloseAsync()
    {
        var apps = Selected().Where(a => a.CanClose).ToList();
        if (apps.Count == 0) return;
        if (!ConfirmDialog.Ask(this, "Close apps",
                $"Ask {apps.Count} app(s) to close, as if you clicked X? Apps with unsaved work may ask you to save first.",
                Describe(apps), "Close", Neon.Orange)) return;
        SetBusy(true);
        try
        {
            var before = apps.Sum(a => a.WorkingSet);
            var r = await MemoryOps.CloseAsync(apps.SelectMany(a => a.Pids).ToList(), TimeSpan.FromSeconds(10));
            _ctx.Log.Cleanup($"MEMORY CLOSE: {string.Join(", ", apps.Select(a => a.Name))}: {r.Exited} process(es) exited, {r.StillRunning.Count} still running (had {ByteSize.Format(before)} in RAM)");
            Status(r.StillRunning.Count == 0
                    ? $"Closed. {r.Exited} process(es) exited. Logged."
                    : $"{r.Exited} process(es) exited; {r.StillRunning.Count} still running (background processes, or an app waiting for you to save). " +
                      "Use End app… to force them.", r.StillRunning.Count == 0 ? Neon.Green : Neon.Amber);
        }
        finally { SetBusy(false); await RefreshAsync(); }
    }

    private async Task EndAsync()
    {
        var apps = Selected().Where(a => a.CanClose).ToList();
        if (apps.Count == 0) return;
        if (!ConfirmDialog.Ask(this, "End apps",
                $"Force-end {apps.Count} app(s) now? Unsaved work in them is lost. Try Close app… first if you can.",
                Describe(apps), "End now", Neon.Red, requiredWord: "END")) return;
        SetBusy(true);
        try
        {
            var before = apps.Sum(a => a.WorkingSet);
            var r = await Task.Run(() => MemoryOps.End(apps.SelectMany(a => a.Pids).ToList()));
            _ctx.Log.Cleanup($"MEMORY END: {string.Join(", ", apps.Select(a => a.Name))}: {r.Ended} ended, {r.Failed} failed (had {ByteSize.Format(before)} in RAM)");
            Status($"Ended {r.Ended} process(es)" + (r.Failed > 0 ? $"; {r.Failed} could not be ended (need admin)." : ".") + " Logged.",
                r.Failed == 0 ? Neon.Green : Neon.Amber);
        }
        finally { SetBusy(false); await RefreshAsync(); }
    }

    private async Task PurgeAsync()
    {
        if (!ConfirmDialog.Ask(this, "Clear cached memory",
                "Empty Windows' cached (standby) memory? Nothing closes and no data is lost, but files and apps you open next load from disk again. " +
                "Windows already gives this memory to apps on demand, so the gain is mostly on paper. Needs one admin prompt.",
                _sys is { } s ? $"Cached now: {ByteSize.FormatGb(s.Cached)}\nAvailable now: {ByteSize.FormatGb(s.Available)}" : "",
                "Clear cached", Neon.Orange)) return;
        SetBusy(true);
        try
        {
            var before = MemoryOps.ReadSystem();
            await MemoryOps.PurgeStandbyAsync();
            await Task.Delay(500);
            var after = MemoryOps.ReadSystem();
            _ctx.Log.Cleanup($"MEMORY CLEAR CACHED: cached {ByteSize.FormatGb(before.Cached)} -> {ByteSize.FormatGb(after.Cached)}; free {ByteSize.FormatGb(before.Available)} -> {ByteSize.FormatGb(after.Available)}");
            Status($"Cleared cached memory: cached {ByteSize.FormatGb(before.Cached)} -> {ByteSize.FormatGb(after.Cached)}. Logged.", Neon.Green);
        }
        catch (MemoryOps.Declined ex) { Status(ex.Message, Neon.Amber); }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            _ctx.Log.Problem("memory", "Clearing cached memory failed", ex.Message);
            Status(ex.Message, Neon.Red);
        }
        finally { SetBusy(false); await RefreshAsync(); }
    }

    private async Task WslDropAsync()
    {
        SetBusy(true);
        try
        {
            var distro = MemoryGrouping.DistroForCacheDrop(await _ctx.Wsl.RunningDistrosAsync());
            if (distro is null) { Status("WSL isn't running, so there is no WSL memory to free.", Neon.TextDim); return; }
            SetBusy(false);
            if (!ConfirmDialog.Ask(this, "Free WSL cache",
                    $"Tell the WSL virtual machine to drop its file cache (runs \"sync; echo 1 > /proc/sys/vm/drop_caches\" as root in {distro})? " +
                    "Nothing stops: Docker, containers and your data are untouched. Windows gets the memory back over the next minute as WSL reports it free.",
                    $"wsl -d {distro} -u root -e sh -c \"sync; echo 1 > /proc/sys/vm/drop_caches\"", "Free WSL cache", Neon.Orange)) return;
            SetBusy(true);
            var before = _rows.Where(r => r.Kind == AppKind.WslVm).Sum(r => r.WorkingSet);
            var r = await _ctx.Wsl.DropPageCacheAsync(distro);
            if (!r.Succeeded)
            {
                _ctx.Log.Problem("memory", "Freeing WSL cache failed", r.StdErr);
                Status("Freeing WSL cache failed: " + (string.IsNullOrWhiteSpace(r.StdErr) ? "wsl returned an error" : r.StdErr.Trim()), Neon.Red);
                return;
            }
            await Task.Delay(5000);
            var after = MemoryOps.WorkingSetOf(_rows.Where(x => x.Kind == AppKind.WslVm).SelectMany(x => x.Pids));
            _ctx.Log.Cleanup($"MEMORY WSL CACHE DROP ({distro}): VmmemWSL in RAM {ByteSize.Format(before)} -> {ByteSize.Format(after)} after 5 s");
            Status($"WSL cache dropped. VmmemWSL: {ByteSize.Format(before)} -> {ByteSize.Format(after)} so far (it keeps shrinking for a minute). Logged.", Neon.Green);
        }
        finally { SetBusy(false); await RefreshAsync(); }
    }

    private static StatTile Tile(string caption) => new() { Caption = caption, Size = new Size(186, 100) };
    private static NeonButton Button(string text, int width, Color accent) => new() { Text = text, Width = width, Accent = accent };
}
