using System.Diagnostics;
using DockWarden.App.Theme;
using DockWarden.Core.Storage;
using DockWarden.Core.Util;

namespace DockWarden.App.Storage;

/// <summary>
/// WizTree-style storage explorer: scan a drive or folder (read-only), browse the size tree and treemap, largest files,
/// file types and known space hogs. The only change it can make is moving one item to the Recycle Bin after confirmation.
/// </summary>
internal sealed class StorageForm : Form
{
    private readonly TrayContext _ctx;
    private readonly ComboBox _drives = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, Width = 330,
        BackColor = Neon.Surface, ForeColor = Neon.Text, Margin = new Padding(0, 9, 8, 0),
    };
    private readonly NeonButton _scan = new() { Text = "Scan", Width = 110 };
    private readonly NeonButton _fast = new() { Text = "Fast scan (admin)", Width = 200, Accent = Neon.Amber };
    private readonly NeonButton _folder = new() { Text = "Scan folder…", Width = 160 };
    private readonly NeonButton _stop = new() { Text = "Stop", Width = 100, Accent = Neon.Orange, Enabled = false };
    private readonly TextBox _search = new()
    {
        Width = 240, BackColor = Neon.Surface, ForeColor = Neon.Text, BorderStyle = BorderStyle.FixedSingle,
        PlaceholderText = "Find files or folders", Margin = new Padding(24, 11, 6, 0),
    };
    private readonly NeonButton _find = new() { Text = "Find", Width = 100 };
    private readonly NeonButton _schedule = new() { Text = "Temp cleanup…", Width = 170, Accent = Neon.Orange };
    private readonly NeonButton _memory = new() { Text = "Memory…", Width = 120 };
    private readonly Label _summary = new();
    private readonly Label _status = new();
    private readonly StorageTreeView _tree = new() { Dock = DockStyle.Fill };
    private readonly TreemapView _map = new() { Dock = DockStyle.Fill };
    private readonly Label _mapTitle = new();
    private readonly NeonButton _mapUp = new() { Text = "Up", Width = 80, Accent = Neon.TextDim };
    private readonly TabStripBar _tabs = new() { Dock = DockStyle.Top };
    private readonly NeonListView _largest = new() { Dock = DockStyle.Fill };
    private readonly NeonListView _types = new() { Dock = DockStyle.Fill };
    private readonly NeonListView _hogs = new() { Dock = DockStyle.Fill };
    private readonly NeonListView _results = new() { Dock = DockStyle.Fill };
    private readonly ContextMenuStrip _menu = new() { Renderer = new NeonMenuRenderer(), ShowImageMargin = false };
    private readonly System.Windows.Forms.Timer _progressTimer = new() { Interval = 200 };
    private readonly SplitContainer _vertical = new() { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, BackColor = Neon.Void, SplitterWidth = 6 };
    private readonly SplitContainer _top = new() { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, BackColor = Neon.Void, SplitterWidth = 6 };

    private ScanResult? _result;
    private CancellationTokenSource? _cts;
    private ScanProgress? _progress;
    private object? _menuTarget;
    private bool _syncing;

    public StorageForm(TrayContext ctx)
    {
        _ctx = ctx;
        Text = "DockWarden: Storage explorer";
        BackColor = Neon.Void;
        ForeColor = Neon.Text;
        Font = Neon.Body();
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1560, 960);
        MinimumSize = new Size(1100, 680);
        Neon.UseDarkTitleBar(this);

        var root = new GridPanel { Dock = DockStyle.Fill, Padding = new Padding(16, 10, 16, 8) };
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 48, BackColor = Color.Transparent, WrapContents = false };
        bar.Controls.AddRange([_drives, _scan, _fast, _folder, _stop, _search, _find, _schedule, _memory]);
        _schedule.Click += (_, _) => _ctx.ShowTempCleanup();
        _memory.Click += (_, _) => _ctx.ShowMemory();

        _summary.Dock = DockStyle.Top;
        _summary.Height = 34;
        _summary.Font = Neon.Light(12f);
        _summary.ForeColor = Neon.Cyan;
        _summary.BackColor = Color.Transparent;
        _summary.Text = "Pick a drive and press Scan. Scanning only reads; nothing is changed.";
        _status.Dock = DockStyle.Bottom;
        _status.Height = 24;
        _status.ForeColor = Neon.TextDim;
        _status.BackColor = Color.Transparent;
        _status.Font = Neon.Body(8.5f);

        // Tree (left)
        var treeHeader = new StorageTreeHeader(_tree) { Dock = DockStyle.Top, Height = 26 };
        _tree.ClientSizeChanged += (_, _) => treeHeader.Invalidate();
        var treeHost = new Panel { Dock = DockStyle.Fill, BackColor = Neon.Surface };
        treeHost.Controls.Add(_tree);
        treeHost.Controls.Add(treeHeader);
        _top.Panel1.Controls.Add(treeHost);

        // Tabs (right)
        _tabs.SetTabs("Largest files", "File types", "Space hogs", "Search");
        var listHost = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Padding = new Padding(0, 4, 0, 0) };
        foreach (var l in new[] { _largest, _types, _hogs, _results }) { listHost.Controls.Add(l); l.Visible = false; }
        _largest.Visible = true;
        var tabHost = new Panel { Dock = DockStyle.Fill, BackColor = Neon.Void };
        tabHost.Controls.Add(listHost);
        tabHost.Controls.Add(_tabs);
        _top.Panel2.Controls.Add(tabHost);
        _tabs.SelectedChanged += i =>
        {
            NeonListView[] lists = [_largest, _types, _hogs, _results];
            for (var k = 0; k < lists.Length; k++) lists[k].Visible = k == i;
        };

        // Treemap (bottom)
        var mapBar = new Panel { Dock = DockStyle.Top, Height = 34, BackColor = Color.Transparent };
        _mapUp.Dock = DockStyle.Right;
        _mapTitle.Dock = DockStyle.Fill;
        _mapTitle.ForeColor = Neon.TextDim;
        _mapTitle.Font = Neon.Body(9f);
        _mapTitle.TextAlign = ContentAlignment.MiddleLeft;
        _mapTitle.BackColor = Color.Transparent;
        _mapTitle.Text = Neon.Track("Treemap");
        mapBar.Controls.Add(_mapTitle);
        mapBar.Controls.Add(_mapUp);
        var mapHost = new Panel { Dock = DockStyle.Fill, BackColor = Neon.Void, Padding = new Padding(0, 0, 0, 2) };
        mapHost.Controls.Add(_map);
        mapHost.Controls.Add(mapBar);
        _vertical.Panel1.Controls.Add(_top);
        _vertical.Panel2.Controls.Add(mapHost);

        root.Controls.Add(_vertical);
        root.Controls.Add(_summary);
        root.Controls.Add(bar);
        root.Controls.Add(_status);
        Controls.Add(root);

        SetupLists();
        SetupMenu();
        LoadDrives();
        _drives.DrawMode = DrawMode.OwnerDrawFixed;
        _drives.ItemHeight = 22;
        _drives.DrawItem += (_, e) =>
        {
            if (e.Index < 0) return;
            var sel = (e.State & DrawItemState.Selected) != 0 && (e.State & DrawItemState.ComboBoxEdit) == 0;
            using (var bg = new SolidBrush(sel ? Color.FromArgb(10, 44, 54) : Neon.Surface)) e.Graphics.FillRectangle(bg, e.Bounds);
            TextRenderer.DrawText(e.Graphics, _drives.Items[e.Index]?.ToString(), _drives.Font, Rectangle.Inflate(e.Bounds, -4, 0), Neon.Text,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
        };

        _scan.Click += async (_, _) => { if (_drives.SelectedItem is DriveItem d) await ScanAsync(d.Path); };
        _fast.Click += async (_, _) => { if (_drives.SelectedItem is DriveItem d) await ScanAsync(d.Path, fast: true); };
        _drives.SelectedIndexChanged += (_, _) => UpdateFastButton();
        var tip = new ToolTip();
        tip.SetToolTip(_fast, "Reads the drive's NTFS file table directly, like WizTree: a few seconds for a whole drive." + Environment.NewLine +
                              "Needs admin rights (one Windows prompt). Read-only. Hard-linked files count once.");
        _folder.Click += async (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { Description = "Folder to scan", UseDescriptionForTitle = true };
            if (dlg.ShowDialog(this) == DialogResult.OK) await ScanAsync(dlg.SelectedPath);
        };
        _stop.Click += (_, _) => _cts?.Cancel();
        _find.Click += async (_, _) => await FindAsync();
        _search.KeyDown += async (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await FindAsync(); } };
        _progressTimer.Tick += (_, _) => ShowProgress();

        _tree.AfterSelect += (_, e) => OnTreeSelect(e.Node);
        _tree.NodeMouseClick += (_, e) => { if (e.Button == MouseButtons.Right && e.Node?.Tag is (DirNode or FileRef) and var tag) OpenMenu(tag, _tree, e.Location); };
        _tree.KeyDown += async (_, e) => { if (e.KeyCode == Keys.Delete && _tree.SelectedNode?.Tag is { } t) await RecycleAsync(t); };
        _map.ItemClicked += item => { _syncing = true; try { RevealInTree(item); } finally { _syncing = false; } };
        _map.ZoomRequested += d => { ShowMap(d); _syncing = true; try { _tree.Reveal(d); } finally { _syncing = false; } };
        _map.ItemContextMenu += (item, p) => { if (item is DirNode or FileRef) OpenMenu(item, _map, p); };
        _mapUp.Click += (_, _) => { if (_map.Folder?.Parent is { } p) ShowMap(p); };

        Shown += (_, _) =>
        {
            _vertical.SplitterDistance = (int)(_vertical.Height * 0.56);
            _top.SplitterDistance = (int)(_top.Width * 0.56);
        };
        FormClosing += (_, _) => _cts?.Cancel();
        FormClosed += (_, _) => ReleaseMemory();
    }

    private sealed record DriveItem(string Path, string Label)
    {
        public override string ToString() => Label;
    }

    private void LoadDrives()
    {
        _drives.Items.Clear();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady || d.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                var label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? "" : $" {d.VolumeLabel}";
                _drives.Items.Add(new DriveItem(d.RootDirectory.FullName,
                    $"{d.Name}{label}   {ByteSize.FormatGb(d.AvailableFreeSpace)} free of {ByteSize.FormatGb(d.TotalSize)}"));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        if (_drives.Items.Count > 0) _drives.SelectedIndex = 0;
    }

    private void SetupLists()
    {
        _largest.Columns.Add("File", 280);
        _largest.Columns.Add("Size", 90);
        _largest.Columns.Add("Type", 90);
        _largest.Columns.Add("Modified", 96);
        _largest.Columns.Add("Folder", 400);
        _types.Columns.Add("Extension", 120);
        _types.Columns.Add("Category", 110);
        _types.Columns.Add("Files", 90);
        _types.Columns.Add("Size", 100);
        _types.Columns.Add("Share", 300);
        _hogs.Columns.Add("What", 130);
        _hogs.Columns.Add("Size", 90);
        _hogs.Columns.Add("Path", 330);
        _hogs.Columns.Add("What to do", 520);
        _results.Columns.Add("Name", 280);
        _results.Columns.Add("Size", 90);
        _results.Columns.Add("Kind", 70);
        _results.Columns.Add("Folder", 460);

        foreach (var l in new[] { _largest, _hogs, _results })
        {
            l.MouseDoubleClick += (_, _) => { if (l.SelectedItems.Count == 1 && l.SelectedItems[0].Tag is { } t) RevealInTree(t, alsoMap: true); };
            l.MouseClick += (_, e) =>
            {
                if (e.Button == MouseButtons.Right && l.GetItemAt(e.X, e.Y) is { Tag: { } t } item) { item.Selected = true; OpenMenu(t, l, e.Location); }
            };
        }
        _hogs.SelectedIndexChanged += (_, _) =>
        {
            if (_hogs.SelectedItems.Count == 1 && _hogs.SelectedItems[0].Tag is Hog h) SetStatus($"{h.Category}: {h.Advice}", Neon.Text);
        };
        _types.MouseDoubleClick += async (_, _) =>
        {
            if (_types.SelectedItems.Count != 1 || _types.SelectedItems[0].Tag is not ExtStat s) return;
            _search.Text = s.Extension == "(none)" ? "" : s.Extension;
            if (_search.Text.Length > 0) await FindAsync();
        };
    }

    private void SetupMenu()
    {
        _menu.ForeColor = Neon.Text;
        _menu.Items.Add("Open in Explorer", null, (_, _) => OpenInExplorer(_menuTarget));
        _menu.Items.Add("Copy path", null, (_, _) => { if (_menuTarget is not null && StorageItems.PathOf(_menuTarget) is { } p) Clipboard.SetText(p); });
        _menu.Items.Add("Show in tree", null, (_, _) => { if (_menuTarget is not null) RevealInTree(_menuTarget, alsoMap: true); });
        _menu.Items.Add("Scan only this folder", null, async (_, _) =>
        {
            var dir = _menuTarget switch { DirNode d => d, FileRef f => f.Dir, _ => null };
            if (dir is not null) await ScanAsync(dir.FullPath);
        });
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Move to Recycle Bin…", null, async (_, _) => { if (_menuTarget is not null) await RecycleAsync(_menuTarget); });
    }

    private void OpenMenu(object target, Control owner, Point at)
    {
        _menuTarget = target is StorageTree.SearchHit h ? (h.File is { } f ? new FileRef(h.Dir, f) : h.Dir) : target is Hog hog ? (object?)hog.Dir ?? hog.File : target;
        if (_menuTarget is null) return;
        var reason = Guard(_menuTarget);
        _menu.Items[^1].Text = reason is null ? "Move to Recycle Bin…" : "Move to Recycle Bin (blocked)";
        _menu.Items[^1].ToolTipText = reason;
        _menu.Show(owner, at);
    }

    // ---------------- Scanning ----------------

    private void UpdateFastButton()
    {
        _fast.Enabled = _cts is null && _drives.SelectedItem is DriveItem d && FastScan.Supports(d.Path);
        _fast.Invalidate();
    }

    private async Task ScanAsync(string path, bool fast = false)
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();
        _progress = new ScanProgress();
        SetScanning(true);
        ReleaseMemory();
        _summary.Text = fast
            ? (FastScan.IsElevated ? $"Reading the file table of {path}…" : $"Fast scan of {path}: approve the Windows admin prompt to continue…")
            : $"Scanning {path}…";
        if (!fast) _progressTimer.Start();
        var token = _cts.Token;
        var progress = _progress;
        try
        {
            var result = fast
                ? await FastScan.ScanAsync(path, token)
                : await Task.Run(() => new StorageScanner(new Win32DirectoryReader()).Scan(path, progress, token));
            var hogs = await Task.Run(() => HogDetector.Find(result, HogContext.Current()));
            if (IsDisposed) return;
            _result = result;
            Show(result, hogs);
            _ctx.Log.Info("storage", $"{(fast ? "Fast-scanned" : "Scanned")} {result.Root.FullPath}: {ByteSize.Format(result.Root.Size)} in {result.Root.FileCount:N0} files, " +
                                     $"{result.Root.DirCount:N0} folders, {result.Duration.TotalSeconds:0.0}s, {result.Errors} unreadable" +
                                     (result.Cancelled ? " (stopped early)" : ""));
        }
        catch (FastScan.Declined ex) { _summary.Text = ex.Message; }
        catch (OperationCanceledException) { _summary.Text = "Scan stopped."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidDataException)
        {
            _summary.Text = "Scan failed: " + ex.Message + (fast ? "  (The normal Scan still works.)" : "");
            _ctx.Log.Problem("storage", "Storage scan failed", ex.Message);
        }
        finally
        {
            _progressTimer.Stop();
            _cts.Dispose();
            _cts = null;
            if (!IsDisposed) SetScanning(false);
        }
    }

    /// <summary>Runs a scan without UI interaction (snapshot mode).</summary>
    public Task ScanForSnapshotAsync(string path) => ScanAsync(path);

    public void ShowTabForSnapshot(int tab) => _tabs.Selected = tab;

    private void SetScanning(bool on)
    {
        _scan.Enabled = _folder.Enabled = _find.Enabled = !on;
        _fast.Enabled = !on && _drives.SelectedItem is DriveItem d && FastScan.Supports(d.Path);
        _stop.Enabled = on;
        UseWaitCursor = on;
        foreach (Control c in new Control[] { _scan, _fast, _folder, _find, _stop }) c.Invalidate();
    }

    private void ShowProgress()
    {
        if (_progress is not { } p) return;
        _summary.Text = $"Scanning…  {Interlocked.Read(ref p.Files):N0} files  ·  {Interlocked.Read(ref p.Dirs):N0} folders  ·  {ByteSize.Format(Interlocked.Read(ref p.Bytes))}";
        _status.Text = p.Current;
    }

    private void Show(ScanResult r, List<Hog> hogs)
    {
        var root = r.Root;
        var text = $"{root.FullPath}  ·  {ByteSize.FormatGb(root.Size)} in {root.FileCount:N0} files, {root.DirCount:N0} folders  ·  {r.Duration.TotalSeconds:0.0}s";
        try
        {
            var drive = new DriveInfo(root.FullPath);
            if (string.Equals(drive.RootDirectory.FullName, root.FullPath, StringComparison.OrdinalIgnoreCase))
                text += $"  ·  {ByteSize.FormatGb(drive.AvailableFreeSpace)} free of {ByteSize.FormatGb(drive.TotalSize)}";
        }
        catch (ArgumentException) { }
        catch (IOException) { }
        if (r.Cancelled) text = "STOPPED EARLY (partial)  ·  " + text;
        if (r.FromFileTable) text += "  ·  fast scan";
        _summary.Text = text;

        var notes = new List<string>();
        if (r.FromFileTable)
        {
            notes.Add("Fast scan from the NTFS file table: every folder is included and hard-linked files count once");
            if (r.Errors > 0) notes.Add($"{r.Errors:N0} damaged file-table records skipped");
        }
        else if (r.Errors > 0) notes.Add($"{r.Errors:N0} folders couldn't be read (system/other users' folders; their contents aren't counted)");
        if (r.CloudOnlyFiles > 0) notes.Add($"{r.CloudOnlyFiles:N0} online-only OneDrive files ({ByteSize.Format(r.CloudOnlyBytes)}) take no space here and count as 0");
        notes.Add("Sizes are space used on disk. Links are not followed, so nothing is counted twice.");
        _status.Text = string.Join("  ·  ", notes);

        _tree.Load(root);
        ShowMap(root);
        FillLargest();
        FillTypes(r.Extensions, root.Size);
        FillHogs(hogs);
        _results.Items.Clear();
        _tabs.SetBadge(2, hogs.Count > 0 ? hogs.Count.ToString() : null);
    }

    private void FillLargest()
    {
        if (_result is null) return;
        var root = _result.Root;
        _largest.BeginUpdate();
        _largest.Items.Clear();
        foreach (var f in _result.TopFiles)
        {
            if (!StorageTree.IsAttached(f.Dir, root)) continue;
            var item = new ListViewItem(f.File.Name) { Tag = f };
            item.SubItems.Add(new ListViewItem.ListViewSubItem(item, ByteSize.Format(f.File.Size)) { Tag = f.File.Size });
            var cat = FileCategories.Of(f.File.Extension);
            item.SubItems.Add(cat).ForeColor = StorageItems.CategoryColor(cat);
            item.SubItems.Add(new ListViewItem.ListViewSubItem(item, StorageItems.Date(f.File.LastWriteUtcTicks)) { Tag = f.File.LastWriteUtcTicks });
            item.SubItems.Add(f.Dir.FullPath).ForeColor = Neon.TextDim;
            _largest.Items.Add(item);
        }
        _largest.EndUpdate();
    }

    private void FillTypes(List<ExtStat> stats, long total)
    {
        _types.BeginUpdate();
        _types.Items.Clear();
        foreach (var s in stats.Take(500))
        {
            var item = new ListViewItem(s.Extension) { Tag = s };
            item.SubItems.Add(s.Category).ForeColor = StorageItems.CategoryColor(s.Category);
            item.SubItems.Add(new ListViewItem.ListViewSubItem(item, s.Files.ToString("N0")) { Tag = s.Files });
            item.SubItems.Add(new ListViewItem.ListViewSubItem(item, ByteSize.Format(s.Bytes)) { Tag = s.Bytes });
            var pct = total > 0 ? 100.0 * s.Bytes / total : 0;
            item.SubItems.Add(new ListViewItem.ListViewSubItem(item, $"{pct,5:0.0}%  {new string('▮', (int)Math.Round(Math.Min(pct, 100) / 2.5))}") { Tag = s.Bytes });
            _types.Items.Add(item);
        }
        _types.EndUpdate();
    }

    private void FillHogs(List<Hog> hogs)
    {
        _hogs.BeginUpdate();
        _hogs.Items.Clear();
        foreach (var h in hogs)
        {
            var item = new ListViewItem(h.Category) { Tag = h };
            item.SubItems.Add(new ListViewItem.ListViewSubItem(item, ByteSize.Format(h.Bytes)) { Tag = h.Bytes });
            item.SubItems.Add(h.Path);
            item.SubItems.Add(h.Advice).ForeColor = Neon.TextDim;
            item.ToolTipText = h.Advice;
            _hogs.Items.Add(item);
        }
        _hogs.EndUpdate();
    }

    private async Task FindAsync()
    {
        if (_result is null || string.IsNullOrWhiteSpace(_search.Text)) return;
        var text = _search.Text;
        var root = _result.Root;
        _status.Text = $"Searching for \"{text}\"…";
        var hits = await Task.Run(() => StorageTree.Search(root, text));
        _results.BeginUpdate();
        _results.Items.Clear();
        foreach (var h in hits)
        {
            var item = new ListViewItem(h.Name) { Tag = h };
            item.SubItems.Add(new ListViewItem.ListViewSubItem(item, ByteSize.Format(h.Size)) { Tag = h.Size });
            item.SubItems.Add(h.File is null ? "folder" : "file");
            item.SubItems.Add(h.File is null ? h.Dir.Parent?.FullPath ?? "" : h.Dir.FullPath).ForeColor = Neon.TextDim;
            if (h.File is null) item.ForeColor = Neon.Cyan;
            _results.Items.Add(item);
        }
        _results.EndUpdate();
        _tabs.SetBadge(3, hits.Count.ToString());
        _tabs.Selected = 3;
        _status.Text = hits.Count == 0 ? $"Nothing named like \"{text}\"." : $"{hits.Count:N0} matches for \"{text}\" ({ByteSize.Format(hits.Sum(h => h.Size))}), largest first.";
    }

    // ---------------- Tree / map sync ----------------

    private void OnTreeSelect(TreeNode? t)
    {
        if (_syncing || t is null) return;
        switch (t.Tag)
        {
            case DirNode d: ShowMap(d); break;
            case FileRef f: if (!ReferenceEquals(_map.Folder, f.Dir)) ShowMap(f.Dir); _map.Highlight(f); break;
        }
    }

    private void ShowMap(DirNode d)
    {
        _map.ShowFolder(d);
        _mapTitle.Text = $"{Neon.Track("Treemap")}    {d.FullPath}  ·  {ByteSize.Format(d.Size)}    (double-click a block to zoom in)";
        _mapUp.Enabled = d.Parent is not null;
        _mapUp.Invalidate();
    }

    private void RevealInTree(object item, bool alsoMap = false)
    {
        var (dir, file) = item switch
        {
            DirNode d => (d, (FileEntry?)null),
            FileRef f => (f.Dir, f.File),
            MoreItems m => (m.Dir, null),
            StorageTree.SearchHit h => (h.Dir, h.File),
            Hog { Dir: { } d } => (d, null),
            Hog { File: { } f } => (f.Dir, f.File),
            _ => (null, null),
        };
        if (dir is null || _result is null || !StorageTree.IsAttached(dir, _result.Root)) return;
        _tree.Reveal(dir, file);
        if (alsoMap)
        {
            ShowMap(file is null ? dir.Parent ?? dir : dir);
            _map.Highlight(file is { } fe ? new FileRef(dir, fe) : dir);
        }
    }

    private static void OpenInExplorer(object? item)
    {
        var path = item is null ? null : StorageItems.PathOf(item);
        if (path is null) return;
        var args = item is FileRef || item is DirNode { Parent: not null } ? $"/select,\"{path}\"" : $"\"{path}\"";
        Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
    }

    // ---------------- Recycle ----------------

    private static string? Guard(object item) => item switch
    {
        DirNode d => DeleteGuard.Check(d.FullPath, true, DeleteGuardContext.Current(), d.IsLink),
        FileRef f => DeleteGuard.Check(f.FullPath, false, DeleteGuardContext.Current()),
        _ => "Nothing to delete.",
    };

    private async Task RecycleAsync(object item)
    {
        if (_result is null || _cts is not null) return;
        if (item is StorageTree.SearchHit h) item = h.File is { } hf ? new FileRef(h.Dir, hf) : h.Dir;
        if (item is not (DirNode or FileRef)) return;
        var path = StorageItems.PathOf(item)!;
        var reason = Guard(item);
        if (reason is not null)
        {
            SetStatus("Not deleted: " + reason, Neon.Orange);
            return;
        }
        var isDir = item is DirNode;
        if (isDir ? !Directory.Exists(path) : !File.Exists(path))
        {
            SetStatus("It no longer exists; removed from the view.", Neon.Amber);
            Detach(item);
            return;
        }
        var size = item is DirNode dn ? dn.Size : ((FileRef)item).File.Size;
        var details = path + Environment.NewLine + Environment.NewLine + (item is DirNode d2
            ? $"Folder: {ByteSize.Format(d2.Size)} in {d2.FileCount:N0} files and {d2.DirCount:N0} sub-folders (as scanned)."
            : $"File: {ByteSize.Format(size)}, modified {StorageItems.Date(((FileRef)item).File.LastWriteUtcTicks)}.");
        var ok = ConfirmDialog.Ask(this, "Move to Recycle Bin",
            $"Move \"{StorageItems.NameOf(item)}\" ({ByteSize.Format(size)}) to the Recycle Bin? You can restore it from there. " +
            "If it's too big for the Recycle Bin, Windows will ask before deleting it permanently.",
            details, "Move to Recycle Bin", Neon.Orange);
        if (!ok) { SetStatus("Cancelled. Nothing was changed.", Neon.TextDim); return; }

        SetStatus($"Moving {path} to the Recycle Bin…", Neon.Cyan);
        RecycleBin.Result r;
        try { r = await RecycleBin.SendAsync(path, Handle); }
        catch (Exception ex)
        {
            SetStatus("Could not move it: " + ex.Message, Neon.Red);
            _ctx.Log.Problem("storage", "Recycle failed: " + path, ex.Message);
            return;
        }
        var gone = isDir ? !Directory.Exists(path) : !File.Exists(path);
        if (gone)
        {
            _ctx.Log.Cleanup($"STORAGE RECYCLED {(isDir ? "folder" : "file")} {path} ({ByteSize.Format(size)})");
            Detach(item);
            SetStatus($"Moved to the Recycle Bin: {path} ({ByteSize.Format(size)}). Empty the Recycle Bin to free the space.", Neon.Green);
        }
        else if (r.Aborted) SetStatus("Cancelled in Windows. Nothing was removed.", Neon.TextDim);
        else
        {
            SetStatus($"Not removed (code 0x{r.Code:X}). Files may be in use or the path is too long.", Neon.Red);
            _ctx.Log.Problem("storage", "Recycle did not remove " + path, $"SHFileOperation code 0x{r.Code:X}, aborted={r.Aborted}");
        }
    }

    /// <summary>Removes a deleted item from the tree data and every view.</summary>
    private void Detach(object item)
    {
        if (_result is null) return;
        DirNode parent;
        switch (item)
        {
            case DirNode d when d.Parent is { } p:
                parent = p;
                StorageTree.RemoveDir(d);
                _result.TopFiles.RemoveAll(f => !StorageTree.IsAttached(f.Dir, _result.Root));
                break;
            case FileRef f:
                parent = f.Dir;
                StorageTree.RemoveFile(f.Dir, f.File);
                _result.TopFiles.RemoveAll(x => x == f);
                break;
            default: return;
        }
        var parentNode = _tree.AllLoaded().FirstOrDefault(t => ReferenceEquals(t.Tag, parent));
        if (parentNode is not null) _tree.Repopulate(parentNode);
        _tree.Invalidate();
        if (_map.Folder is null || !StorageTree.IsAttached(_map.Folder, _result.Root)) ShowMap(parent);
        else ShowMap(_map.Folder);
        FillLargest();
        var root = _result.Root;
        _ = Task.Run(() => (StorageTree.ExtensionStats(root), HogDetector.Find(_result, HogContext.Current())))
            .ContinueWith(t =>
            {
                if (IsDisposed || t.IsFaulted || !ReferenceEquals(_result?.Root, root)) return;
                _result.Extensions = t.Result.Item1;
                FillTypes(t.Result.Item1, root.Size);
                FillHogs(t.Result.Item2);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        _results.Items.Clear();
    }

    private void SetStatus(string text, Color color)
    {
        _status.Text = text;
        _status.ForeColor = color;
    }

    /// <summary>Drop the scan so the tray app goes back to a small footprint.</summary>
    private void ReleaseMemory()
    {
        _result = null;
        _tree.Nodes.Clear();
        _map.ShowFolder(null);
        _largest.Items.Clear();
        _types.Items.Clear();
        _hogs.Items.Clear();
        _results.Items.Clear();
        GC.Collect(2, GCCollectionMode.Aggressive, true, true);
    }
}
