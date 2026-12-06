using DockWarden.App.Theme;
using DockWarden.Core.Docker;
using DockWarden.Core.Logging;
using DockWarden.Core.Monitoring;
using DockWarden.Core.Util;

namespace DockWarden.App;

/// <summary>Read-only dashboard (stage 1). All data comes from the tray's snapshots; nothing here runs docker.</summary>
internal sealed class DashboardForm : Form
{
    private readonly TrayContext _ctx;

    private readonly StatTile _vhdxTile = new() { Caption = "vhdx on disk" };
    private readonly StatTile _usedTile = new() { Caption = "docker uses" };
    private readonly StatTile _slackTile = new() { Caption = "shrinkable" };
    private readonly StatTile _hostTile = new() { Caption = "host free" };
    private readonly StatTile _engineTile = new() { Caption = "engine" };
    private readonly UsageBar _bar = new() { Dock = DockStyle.Top };
    private readonly Label _banner = new();
    private readonly Label _status = new();
    private readonly NeonButton _refresh = new() { Text = "Refresh", Width = 100 };
    private readonly NeonButton _cleanup = new() { Text = "Cleanup", Width = 100, Accent = Neon.Orange };
    private readonly NeonButton _volumes = new() { Text = "Volumes", Width = 100, Accent = Neon.Orange };
    private readonly NeonButton _shrink = new() { Text = "Shrink", Width = 90, Accent = Neon.Orange };
    private readonly NeonButton _repair = new() { Text = "Repair", Width = 90, Accent = Neon.Orange };
    private readonly NeonButton _storage = new() { Text = "Storage", Width = 100 };
    private readonly NeonButton _settings = new() { Text = "Settings", Width = 100 };
    private readonly NeonButton _logs = new() { Text = "Logs", Width = 76 };
    private readonly TabStripBar _tabs = new() { Dock = DockStyle.Top };
    private readonly Panel _tabHost = new() { Dock = DockStyle.Fill, BackColor = Neon.Void, Padding = new Padding(6) };

    private readonly NeonListView _breakdown = new() { Dock = DockStyle.Fill };
    private readonly NeonListView _images = new() { Dock = DockStyle.Fill };
    private readonly NeonListView _containers = new() { Dock = DockStyle.Fill };
    private readonly NeonListView _problems = new() { Dock = DockStyle.Fill };

    public DashboardForm(TrayContext ctx)
    {
        _ctx = ctx;
        Text = "DockWarden";
        Icon = TrayIconRenderer.Render(HealthLevel.Unknown, EngineState.Running, 32);
        BackColor = Neon.Void;
        ForeColor = Neon.Text;
        Font = Neon.Body();
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1180, 820);
        MinimumSize = new Size(900, 600);
        Neon.UseDarkTitleBar(this);

        BuildLayout();
        BuildLists();

        _ctx.SnapshotUpdated += OnSnapshot;
        _ctx.RefreshingChanged += OnRefreshing;
        _ctx.Log.ProblemLogged += OnProblemLogged;
        FormClosed += (_, _) =>
        {
            _ctx.SnapshotUpdated -= OnSnapshot;
            _ctx.RefreshingChanged -= OnRefreshing;
            _ctx.Log.ProblemLogged -= OnProblemLogged;
        };

        if (_ctx.LastSnapshot is { } snap) OnSnapshot(snap);
        else _status.Text = "Waiting for the first scan…";
    }

    private void BuildLayout()
    {
        var root = new GridPanel { Dock = DockStyle.Fill, Padding = new Padding(18, 12, 18, 12) };
        Controls.Add(root);

        // Header ---------------------------------------------------------------
        var header = new Panel { Dock = DockStyle.Top, Height = 64, BackColor = Color.Transparent };
        header.Paint += (_, e) =>
        {
            using var title = Neon.Heading(20f);
            using var sub = Neon.Body(8.5f);
            using var cyan = new SolidBrush(Neon.Cyan);
            using var dim = new SolidBrush(Neon.TextDim);
            e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            e.Graphics.DrawString(Neon.Track("DockWarden"), title, cyan, 0, 4);
            e.Graphics.DrawString(Neon.Track("docker storage monitor"), sub, dim, 3, 40);
            Neon.GlowLine(e.Graphics, new Point(0, header.Height - 4), new Point(header.Width, header.Height - 4), Neon.CyanDim, 2);
        };
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Right, FlowDirection = FlowDirection.LeftToRight, Width = 740,
            BackColor = Color.Transparent, Padding = new Padding(0, 10, 0, 0),
        };
        buttons.Controls.AddRange([_refresh, _storage, _cleanup, _volumes, _shrink, _repair, _settings, _logs]);
        _shrink.Click += (_, _) => _ctx.ShowShrink();
        _repair.Click += (_, _) => _ctx.ShowRepair();
        header.Controls.Add(buttons);
        _refresh.Click += async (_, _) => await _ctx.RefreshAsync();
        _cleanup.Click += (_, _) => _ctx.ShowCleanup();
        _volumes.Click += (_, _) => _ctx.ShowVolumes();
        _settings.Click += (_, _) => _ctx.ShowSettings();
        _storage.Click += (_, _) => _ctx.ShowStorage();
        _logs.Click += (_, _) => _ctx.OpenLogs();

        // Tiles ----------------------------------------------------------------
        var tiles = new FlowLayoutPanel
        {
            Dock = DockStyle.Top, Height = 112, BackColor = Color.Transparent,
            Padding = new Padding(0, 10, 0, 0), WrapContents = false,
        };
        tiles.Controls.AddRange([_vhdxTile, _usedTile, _slackTile, _hostTile, _engineTile]);
        tiles.Resize += (_, _) =>
        {
            var w = Math.Max(150, (tiles.ClientSize.Width - 12) / 5 - 12);
            foreach (Control c in tiles.Controls) c.Width = w;
        };

        _banner.Dock = DockStyle.Top;
        _banner.Height = 0;
        _banner.Font = Neon.Body(9.5f);
        _banner.ForeColor = Neon.Orange;
        _banner.BackColor = Color.FromArgb(30, 18, 6);
        _banner.Padding = new Padding(12, 0, 12, 0);
        _banner.TextAlign = ContentAlignment.MiddleLeft;

        var barSpacer = new Panel { Dock = DockStyle.Top, Height = 8, BackColor = Color.Transparent };

        _status.Dock = DockStyle.Bottom;
        _status.Height = 26;
        _status.ForeColor = Neon.TextDim;
        _status.BackColor = Color.Transparent;
        _status.Font = Neon.Body(8.5f);
        _status.TextAlign = ContentAlignment.MiddleLeft;

        _tabs.SetTabs("Breakdown", "Largest images", "Stopped containers", "Problems");
        _tabs.SelectedChanged += ShowTab;

        // Dock order: last added docks first among Top-docked controls.
        root.Controls.Add(_tabHost);
        root.Controls.Add(_tabs);
        root.Controls.Add(_bar);
        root.Controls.Add(barSpacer);
        root.Controls.Add(_banner);
        root.Controls.Add(tiles);
        root.Controls.Add(header);
        root.Controls.Add(_status);
        ShowTab(0);
    }

    private void BuildLists()
    {
        _breakdown.Columns.Add("Category", 200);
        _breakdown.Columns.Add("Count", 90);
        _breakdown.Columns.Add("Active", 90);
        _breakdown.Columns.Add("Size", 140);
        _breakdown.Columns.Add("Reclaimable", 140);
        _breakdown.Columns.Add("Cleaned by", 380);

        _images.Columns.Add("Image", 420);
        _images.Columns.Add("ID", 120);
        _images.Columns.Add("Size", 110);
        _images.Columns.Add("Created", 150);
        _images.Columns.Add("Age", 90);
        _images.Columns.Add("Used by", 260);

        _containers.Columns.Add("Name", 260);
        _containers.Columns.Add("Image", 300);
        _containers.Columns.Add("State", 110);
        _containers.Columns.Add("Stopped for", 120);
        _containers.Columns.Add("Compose project", 170);
        _containers.Columns.Add("ID", 120);

        _problems.Columns.Add("Time", 150);
        _problems.Columns.Add("Source", 160);
        _problems.Columns.Add("Problem", 560);
        _problems.Columns.Add("Count", 70);
        _problems.Columns.Add("Detail", 500);
        _problems.ItemActivate += (_, _) =>
        {
            if (_problems.SelectedItems.Count == 0) return;
            var i = _problems.SelectedItems[0];
            var text = string.Join(Environment.NewLine, i.SubItems.Cast<ListViewItem.ListViewSubItem>().Select(s => s.Text));
            Clipboard.SetText(text);
            _status.Text = "Problem copied to clipboard.";
        };
    }

    public void SelectTab(int index) => _tabs.Selected = index;

    private void ShowTab(int index)
    {
        _tabHost.Controls.Clear();
        _tabHost.Controls.Add(index switch
        {
            0 => _breakdown,
            1 => _images,
            2 => _containers,
            _ => _problems,
        });
        if (index == 3) FillProblems(_ctx.LastSnapshot);
    }

    private void OnRefreshing(bool busy)
    {
        _refresh.Enabled = !busy;
        if (busy) _status.Text = "Scanning…";
    }

    private void OnProblemLogged(ProblemEntry _)
    {
        if (IsDisposed) return;
        BeginInvoke(() => { if (_tabs.Selected == 3) FillProblems(_ctx.LastSnapshot); UpdateProblemBadge(); });
    }

    private void OnSnapshot(MonitorSnapshot snap)
    {
        var s = _ctx.Settings;
        var vhdxLevel = HealthEvaluator.VhdxLevel(snap.Vhdx?.SizeOnDisk, s);
        var hostLevel = HealthEvaluator.HostFreeLevel(snap.HostDrive?.FreeBytes, s);
        Icon = TrayIconRenderer.Render(HealthEvaluator.Overall(snap, s), snap.Engine.State, 32);

        // Tiles
        if (snap.Vhdx is { } v)
        {
            _vhdxTile.Value = ByteSize.FormatGb(v.SizeOnDisk);
            _vhdxTile.Sub = $"green < {s.GreenBelowGb:0} · red > {s.RedAboveGb:0} GB";
            _vhdxTile.Accent = Neon.ForLevel(vhdxLevel);
        }
        else
        {
            _vhdxTile.Value = "not found";
            _vhdxTile.Sub = "set the path in Settings";
            _vhdxTile.Accent = Neon.Grey;
        }

        _usedTile.Value = snap.Usage is { } u ? ByteSize.FormatGb(u.TotalBytes) : "—";
        _usedTile.Sub = snap.Usage is { } u2 ? $"{ByteSize.FormatGb(u2.ReclaimableBytes)} reclaimable" : "engine not available";
        _usedTile.Accent = snap.Usage is null ? Neon.Grey : Neon.Cyan;

        _slackTile.Value = snap.ShrinkableBytes is { } gap ? ByteSize.FormatGb(gap) : "—";
        _slackTile.Sub = "vhdx minus docker usage";
        _slackTile.Accent = HealthEvaluator.SuggestShrink(snap, s) ? Neon.Orange : Neon.Cyan;

        if (snap.HostDrive is { } d)
        {
            _hostTile.Value = ByteSize.FormatGb(d.FreeBytes);
            _hostTile.Sub = $"{d.Root} of {ByteSize.FormatGb(d.TotalBytes)}";
            _hostTile.Accent = Neon.ForLevel(hostLevel);
        }

        _engineTile.Value = snap.Engine.State switch
        {
            EngineState.Running => "ONLINE",
            EngineState.Starting => "STARTING",
            EngineState.NotRunning => "OFFLINE",
            EngineState.NotResponding => "HUNG",
            EngineState.CliMissing => "NO CLI",
            _ => "ERROR",
        };
        _engineTile.Sub = snap.Engine.State == EngineState.Running
            ? $"v{snap.Engine.ServerVersion}"
            : $"for {Ago(snap.EngineStateDuration)}";
        _engineTile.Accent = snap.Engine.State switch
        {
            EngineState.Running => Neon.Green,
            EngineState.Starting or EngineState.NotRunning => Neon.Grey,
            _ => Neon.Orange,
        };

        // Banner
        var notes = new List<string>();
        if (HealthEvaluator.SuggestShrink(snap, s))
            notes.Add($"▲ The vhdx is {ByteSize.FormatGb(snap.ShrinkableBytes ?? 0)} bigger than what Docker uses. Shrink disk would give that back to Windows.");
        if (snap.Engine.State is EngineState.NotResponding or EngineState.Starting && snap.EngineStateDuration > TimeSpan.FromMinutes(s.StuckStartingMinutes))
            notes.Add($"▲ Engine {snap.Engine.Label.ToLowerInvariant()} for {Ago(snap.EngineStateDuration)}. Use Repair to restart it cleanly.");
        if (hostLevel != HealthLevel.Green && snap.HostDrive is { } hd)
            notes.Add($"▲ Only {ByteSize.FormatGb(hd.FreeBytes)} free on {hd.Root}.");
        notes.AddRange(snap.Warnings.Select(w => "• " + w));
        _banner.Text = string.Join(Environment.NewLine, notes);
        _banner.Height = notes.Count == 0 ? 0 : 12 + notes.Count * 20;

        // Usage bar
        var segs = new List<UsageBar.Segment>();
        if (snap.Usage is { } usage)
        {
            Color[] palette = [Neon.Cyan, Color.FromArgb(0, 150, 255), Neon.Green, Color.FromArgb(180, 110, 255)];
            var i = 0;
            foreach (var r in usage.Rows)
                segs.Add(new UsageBar.Segment($"{r.Category} {ByteSize.FormatGb(r.SizeBytes)}", r.SizeBytes, palette[i++ % palette.Length]));
        }
        _bar.SetData(segs, snap.Vhdx?.SizeOnDisk ?? 0);

        FillBreakdown(snap);
        FillImages(snap);
        FillContainers(snap);
        FillProblems(snap);

        _status.Text = $"Last scan {snap.TakenAt:HH:mm:ss} · vhdx: {snap.Vhdx?.Path ?? "not found"} · sizes in decimal GB (same as docker)";
    }

    private void FillBreakdown(MonitorSnapshot snap)
    {
        _breakdown.BeginUpdate();
        _breakdown.Items.Clear();
        if (snap.Usage is { } usage)
        {
            foreach (var r in usage.Rows)
            {
                var item = new ListViewItem(r.Category);
                AddSub(item, r.TotalCount.ToString(), r.TotalCount);
                AddSub(item, r.ActiveCount.ToString(), r.ActiveCount);
                AddSub(item, ByteSize.Format(r.SizeBytes), r.SizeBytes);
                AddSub(item, ByteSize.Format(r.ReclaimableBytes), r.ReclaimableBytes);
                item.SubItems.Add(r.Category switch
                {
                    "Images" => "Cleanup: dangling + unused older than N days",
                    "Containers" => "Cleanup: stopped longer than N days",
                    "Build Cache" => "Cleanup: builder prune to a size cap",
                    "Local Volumes" => "Volumes window only, one by one. Never automatic.",
                    _ => "",
                });
                if (r.Category == "Local Volumes") item.SubItems[^1].ForeColor = Neon.Orange;
                _breakdown.Items.Add(item);
            }
            var total = new ListViewItem("TOTAL") { ForeColor = Neon.Cyan };
            AddSub(total, "", 0);
            AddSub(total, "", 0);
            AddSub(total, ByteSize.Format(usage.TotalBytes), usage.TotalBytes);
            AddSub(total, ByteSize.Format(usage.ReclaimableBytes), usage.ReclaimableBytes);
            _breakdown.Items.Add(total);
        }
        _breakdown.EndUpdate();
    }

    private void FillImages(MonitorSnapshot snap)
    {
        var usedBy = snap.Containers
            .GroupBy(c => c.ImageId)
            .ToDictionary(g => g.Key, g => g.ToList());
        _images.BeginUpdate();
        _images.Items.Clear();
        foreach (var img in snap.Images.OrderByDescending(i => i.SizeBytes).Take(200))
        {
            var item = new ListViewItem(img.DisplayName);
            if (img.IsDangling) item.ForeColor = Neon.TextDim;
            item.SubItems.Add(img.ShortId);
            AddSub(item, ByteSize.Format(img.SizeBytes), img.SizeBytes);
            AddSub(item, img.Created?.LocalDateTime.ToString("yyyy-MM-dd HH:mm") ?? "", img.Created ?? DateTimeOffset.MinValue);
            var age = img.Created is { } c ? snap.TakenAt - c : (TimeSpan?)null;
            AddSub(item, Ago(age), age ?? TimeSpan.Zero);
            if (usedBy.TryGetValue(img.Id, out var users))
            {
                var running = users.Count(u => u.IsRunning);
                var projects = users.Select(u => u.ComposeProject).Where(p => p is not null).Distinct().ToList();
                var text = $"{users.Count} container(s){(running > 0 ? $", {running} running" : "")}" +
                           (projects.Count > 0 ? $" · compose: {string.Join(", ", projects)}" : "");
                item.SubItems.Add(text).ForeColor = running > 0 ? Neon.Green : Neon.Cyan;
            }
            else
            {
                item.SubItems.Add(img.IsDangling ? "dangling" : "unused").ForeColor = Neon.TextDim;
            }
            item.ToolTipText = img.Id;
            _images.Items.Add(item);
        }
        _images.EndUpdate();
    }

    private void FillContainers(MonitorSnapshot snap)
    {
        _containers.BeginUpdate();
        _containers.Items.Clear();
        foreach (var c in snap.Containers.Where(c => !c.IsRunning).OrderByDescending(c => c.StoppedFor(snap.TakenAt)))
        {
            var item = new ListViewItem(c.Name);
            item.SubItems.Add(c.ImageRef);
            item.SubItems.Add(c.Status);
            var stopped = c.StoppedFor(snap.TakenAt);
            AddSub(item, Ago(stopped), stopped ?? TimeSpan.Zero);
            item.SubItems.Add(c.ComposeProject ?? "").ForeColor = Neon.Cyan;
            item.SubItems.Add(c.ShortId);
            if (stopped > TimeSpan.FromDays(7)) item.SubItems[3].ForeColor = Neon.Orange;
            item.ToolTipText = c.Id;
            _containers.Items.Add(item);
        }
        var running = snap.Containers.Count(c => c.IsRunning);
        _tabs.SetBadge(2, $"[{snap.Containers.Count - running}]");
        _containers.EndUpdate();
    }

    private void FillProblems(MonitorSnapshot? snap)
    {
        _problems.BeginUpdate();
        _problems.Items.Clear();
        foreach (var p in _ctx.Log.ReadRecentProblems(TimeSpan.FromDays(7)))
        {
            var item = new ListViewItem(p.Time.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss")) { Tag = p.Time };
            item.SubItems[0].Tag = p.Time;
            item.SubItems.Add("DockWarden: " + p.Source);
            item.SubItems.Add(p.Message).ForeColor = Neon.Orange;
            AddSub(item, p.Repeats.ToString(), p.Repeats);
            item.SubItems.Add(p.Detail?.ReplaceLineEndings(" ⏎ ") ?? "");
            item.ToolTipText = p.Detail;
            _problems.Items.Add(item);
        }
        foreach (var f in snap?.DesktopLogFindings ?? [])
        {
            var item = new ListViewItem(f.Time.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"));
            item.SubItems[0].Tag = f.Time;
            item.SubItems.Add("Docker Desktop log").ForeColor = Neon.TextDim;
            item.SubItems.Add(f.Message);
            AddSub(item, f.Count.ToString(), f.Count);
            item.SubItems.Add($"{f.File} [{f.Component}]");
            item.ToolTipText = f.Message;
            _problems.Items.Add(item);
        }
        // Newest first across both sources.
        var sorted = _problems.Items.Cast<ListViewItem>()
            .OrderByDescending(i => (DateTimeOffset)i.SubItems[0].Tag!).ToList();
        _problems.Items.Clear();
        _problems.Items.AddRange(sorted.ToArray());
        _problems.EndUpdate();
        UpdateProblemBadge();
    }

    private void UpdateProblemBadge()
    {
        var recent = _ctx.Log.ReadRecentProblems(TimeSpan.FromHours(24)).Count;
        _tabs.SetBadge(3, recent > 0 ? $"[{recent}]" : null);
    }

    private static void AddSub(ListViewItem item, string text, IComparable sortKey) =>
        item.SubItems.Add(new ListViewItem.ListViewSubItem(item, text) { Tag = sortKey });

    private static string Ago(TimeSpan? t) => t switch
    {
        null => "",
        { TotalDays: >= 2 } x => $"{x.TotalDays:0} days",
        { TotalHours: >= 2 } x => $"{x.TotalHours:0} h",
        { TotalMinutes: >= 1 } x => $"{x.TotalMinutes:0} min",
        _ => "just now",
    };
}
