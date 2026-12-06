using System.Runtime.InteropServices;
using DockWarden.App.Theme;
using DockWarden.Core.Storage;
using DockWarden.Core.Util;

namespace DockWarden.App.Storage;

/// <summary>Lazy, owner-drawn size tree: name, size, share of parent (bar), files, modified.</summary>
internal sealed class StorageTreeView : TreeView
{
    public const int ColSize = 92, ColPct = 130, ColFiles = 96, ColDate = 100;
    public const int ColumnsWidth = ColSize + ColPct + ColFiles + ColDate;
    private const int MaxChildren = 300;
    private const int Step = 18;
    private static readonly object Placeholder = new();

    public StorageTreeView()
    {
        DrawMode = TreeViewDrawMode.OwnerDrawAll;
        FullRowSelect = true;
        ShowLines = false;
        ShowPlusMinus = false;
        ShowRootLines = false;
        HideSelection = false;
        BorderStyle = BorderStyle.None;
        BackColor = Neon.Surface;
        ForeColor = Neon.Text;
        Font = Neon.Body(9f);
        ItemHeight = 22;
        Indent = Step;
        DoubleBuffered = true;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _ = SetWindowTheme(Handle, "DarkMode_Explorer", null);
    }

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? appName, string? idList);

    public void Load(DirNode root)
    {
        BeginUpdate();
        Nodes.Clear();
        var t = Make(root);
        Nodes.Add(t);
        Populate(t);
        t.Expand();
        SelectedNode = t;
        EndUpdate();
    }

    private static TreeNode Make(object item)
    {
        var t = new TreeNode(StorageItems.NameOf(item)) { Tag = item };
        if (item is DirNode d && (d.Children.Count > 0 || d.Files.Length > 0)) t.Nodes.Add(new TreeNode { Tag = Placeholder });
        return t;
    }

    public void Populate(TreeNode t)
    {
        if (t.Tag is not DirNode d) return;
        if (t.Nodes.Count == 1 && t.Nodes[0].Tag == Placeholder) { }
        else if (t.Nodes.Count > 0) return;
        t.Nodes.Clear();
        foreach (var (item, _) in StorageItems.Entries(d, MaxChildren)) t.Nodes.Add(Make(item));
    }

    /// <summary>Re-reads a folder's rows after something inside it was removed.</summary>
    public void Repopulate(TreeNode t)
    {
        var expanded = t.IsExpanded;
        t.Nodes.Clear();
        t.Nodes.Add(new TreeNode { Tag = Placeholder });
        Populate(t);
        if (expanded) t.Expand();
    }

    protected override void OnBeforeExpand(TreeViewCancelEventArgs e)
    {
        if (e.Node is not null) Populate(e.Node);
        base.OnBeforeExpand(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        var t = GetNodeAt(e.Location);
        if (t is null) return;
        SelectedNode = t;
        if (e.Button == MouseButtons.Left && e.X >= GlyphX(t) - 4 && e.X <= GlyphX(t) + 14 && t.Nodes.Count > 0)
        {
            if (t.IsExpanded) t.Collapse(); else t.Expand();
        }
    }

    private static int GlyphX(TreeNode t) => 6 + t.Level * Step;

    protected override void OnDrawNode(DrawTreeNodeEventArgs e)
    {
        var t = e.Node;
        if (t is null || e.Bounds.Height <= 0) return;
        var g = e.Graphics;
        var w = ClientSize.Width;
        var row = new Rectangle(0, e.Bounds.Y, w, e.Bounds.Height);
        var selected = (e.State & TreeNodeStates.Selected) != 0;
        using (var bg = new SolidBrush(selected ? Color.FromArgb(10, 44, 54) : Neon.Surface)) g.FillRectangle(bg, row);
        if (selected) { using var p = new Pen(Neon.Cyan, 2); g.DrawLine(p, 1, row.Top + 2, 1, row.Bottom - 2); }

        var item = t.Tag;
        var x = GlyphX(t);
        var midY = row.Top + row.Height / 2;
        if (t.Nodes.Count > 0)
        {
            using var b = new SolidBrush(Neon.CyanDim);
            Point[] tri = t.IsExpanded
                ? [new(x, midY - 2), new(x + 8, midY - 2), new(x + 4, midY + 3)]
                : [new(x + 2, midY - 4), new(x + 7, midY), new(x + 2, midY + 4)];
            g.FillPolygon(b, tri);
        }
        var color = StorageItems.ColorOf(item!);
        using (var b = new SolidBrush(item is DirNode ? Color.FromArgb(70, color) : color))
            g.FillRectangle(b, x + 14, midY - 4, 9, 9);
        if (item is DirNode)
        {
            using var p = new Pen(color);
            g.DrawRectangle(p, x + 14, midY - 4, 8, 8);
        }

        var colStart = w - ColumnsWidth;
        var nameRect = new Rectangle(x + 28, row.Top, Math.Max(10, colStart - x - 34), row.Height);
        var name = t.Text;
        var dimName = item is MoreItems;
        if (item is DirNode dn)
        {
            if (dn.IsLink) { name += "  → link (not followed)"; dimName = true; }
            else if ((dn.Flags & DirFlags.Denied) != 0) name += "  (not readable)";
        }
        if (item is FileRef { File.CloudOnly: true }) { name += "  (online-only)"; dimName = true; }
        TextRenderer.DrawText(g, name, Font, nameRect, dimName ? Neon.TextDim : Neon.Text,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        var size = item switch { DirNode d => d.Size, FileRef f => f.File.Size, MoreItems m => m.Bytes, _ => 0 };
        var parentSize = (t.Parent?.Tag as DirNode)?.Size ?? size;
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.Right | TextFormatFlags.NoPrefix;
        TextRenderer.DrawText(g, ByteSize.Format(size), Font, new Rectangle(colStart, row.Top, ColSize - 8, row.Height), Neon.Text, flags);

        var pct = parentSize > 0 ? (double)size / parentSize : 0;
        var bar = new Rectangle(colStart + ColSize + 4, midY - 4, 70, 8);
        using (var b = new SolidBrush(Neon.CyanFaint)) g.FillRectangle(b, bar);
        using (var b = new SolidBrush(pct > 0.5 ? Neon.Orange : Neon.Cyan))
            g.FillRectangle(b, bar.X, bar.Y, (int)Math.Round(bar.Width * Math.Clamp(pct, 0, 1)), bar.Height);
        TextRenderer.DrawText(g, $"{pct * 100:0.0}%", Font, new Rectangle(bar.Right + 2, row.Top, ColPct - 78, row.Height), Neon.TextDim, flags);

        var files = item switch { DirNode d => d.FileCount.ToString("N0"), MoreItems m => m.Count.ToString("N0"), _ => "" };
        TextRenderer.DrawText(g, files, Font, new Rectangle(colStart + ColSize + ColPct, row.Top, ColFiles - 8, row.Height), Neon.TextDim, flags);
        var date = item switch { DirNode d => StorageItems.Date(d.LastWriteUtcTicks), FileRef f => StorageItems.Date(f.File.LastWriteUtcTicks), _ => "" };
        TextRenderer.DrawText(g, date, Font, new Rectangle(colStart + ColSize + ColPct + ColFiles, row.Top, ColDate - 8, row.Height), Neon.TextDim, flags);
    }

    /// <summary>Expands down to the folder (and file) and selects it.</summary>
    public TreeNode? Reveal(DirNode dir, FileEntry? file = null)
    {
        if (Nodes.Count == 0) return null;
        var chain = new List<DirNode>();
        for (var n = dir; n is not null; n = n.Parent) chain.Insert(0, n);
        var t = Nodes[0];
        if (!ReferenceEquals(t.Tag, chain[0])) return null;
        BeginUpdate();
        for (var i = 1; i < chain.Count; i++)
        {
            Populate(t);
            t.Expand();
            var next = t.Nodes.Cast<TreeNode>().FirstOrDefault(x => ReferenceEquals(x.Tag, chain[i]));
            if (next is null) break;
            t = next;
        }
        if (file is { } f)
        {
            Populate(t);
            t.Expand();
            t = t.Nodes.Cast<TreeNode>().FirstOrDefault(x => x.Tag is FileRef fr && fr.File == f) ?? t;
        }
        EndUpdate();
        SelectedNode = t;
        t.EnsureVisible();
        return t;
    }

    public IEnumerable<TreeNode> AllLoaded()
    {
        var stack = new Stack<TreeNode>(Nodes.Cast<TreeNode>());
        while (stack.Count > 0)
        {
            var t = stack.Pop();
            yield return t;
            foreach (TreeNode c in t.Nodes) stack.Push(c);
        }
    }
}

/// <summary>Column titles drawn to line up with the tree's right-hand columns.</summary>
internal sealed class StorageTreeHeader(StorageTreeView tree) : Control
{
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        using (var bg = new SolidBrush(Neon.Void)) g.FillRectangle(bg, ClientRectangle);
        using var f = Neon.Body(7.5f);
        var colStart = tree.ClientSize.Width - StorageTreeView.ColumnsWidth;
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
        void Col(string text, int x, int w, bool right) =>
            TextRenderer.DrawText(g, Neon.Track(text), f, new Rectangle(x, 0, w, Height), Neon.TextDim, flags | (right ? TextFormatFlags.Right : TextFormatFlags.Left));
        Col("Name", 10, colStart - 10, false);
        Col("Size", colStart, StorageTreeView.ColSize - 8, true);
        Col("% of parent", colStart + StorageTreeView.ColSize + 4, StorageTreeView.ColPct, false);
        Col("Files", colStart + StorageTreeView.ColSize + StorageTreeView.ColPct, StorageTreeView.ColFiles - 8, true);
        Col("Modified", colStart + StorageTreeView.ColSize + StorageTreeView.ColPct + StorageTreeView.ColFiles, StorageTreeView.ColDate - 8, true);
        using var pen = new Pen(Neon.CyanDim);
        g.DrawLine(pen, 0, Height - 1, Width, Height - 1);
    }
}
