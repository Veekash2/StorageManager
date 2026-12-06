using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace DockWarden.App.Theme;

/// <summary>Panel that paints the grid backdrop. Children with transparent backgrounds show the grid through.</summary>
internal class GridPanel : Panel
{
    public GridPanel()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        BackColor = Neon.Void;
    }

    protected override void OnPaintBackground(PaintEventArgs e) => Neon.PaintGrid(e.Graphics, ClientRectangle);
}

/// <summary>A labelled number with a glowing outline.</summary>
internal sealed class StatTile : Control
{
    private string _caption = "";
    private string _value = "—";
    private string _sub = "";
    private Color _accent = Neon.Cyan;

    public StatTile()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw, true);
        BackColor = Color.Transparent;
        Size = new Size(190, 96);
        Margin = new Padding(6);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Caption { get => _caption; set { _caption = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Value { get => _value; set { _value = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Sub { get => _sub; set { _sub = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color Accent { get => _accent; set { _accent = value; Invalidate(); } }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        var r = new Rectangle(5, 5, Width - 11, Height - 11);
        using (var fill = new SolidBrush(Color.FromArgb(220, Neon.Surface)))
        using (var path = Neon.RoundRect(r, 4))
            g.FillPath(fill, path);
        Neon.GlowRect(g, r, _accent, 4, 3);

        using var capFont = Neon.Body(7.5f);
        using var valFont = Neon.Light(20f);
        using var subFont = Neon.Body(8f);
        using var capBrush = new SolidBrush(Neon.TextDim);
        using var valBrush = new SolidBrush(_accent);
        g.DrawString(Neon.Track(_caption), capFont, capBrush, r.Left + 10, r.Top + 8);
        g.DrawString(_value, valFont, valBrush, r.Left + 8, r.Top + 24);
        g.DrawString(_sub, subFont, capBrush, new RectangleF(r.Left + 10, r.Bottom - 22, r.Width - 16, 18));
    }
}

/// <summary>
/// Horizontal bar: total width = vhdx size on disk; coloured segments = Docker's categories;
/// the dark remainder is space a shrink could give back.
/// </summary>
internal sealed class UsageBar : Control
{
    public sealed record Segment(string Label, long Bytes, Color Color);

    private IReadOnlyList<Segment> _segments = [];
    private long _total;

    public UsageBar()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw, true);
        BackColor = Color.Transparent;
        Height = 64;
    }

    public void SetData(IReadOnlyList<Segment> segments, long total)
    {
        _segments = segments;
        _total = Math.Max(total, segments.Sum(s => s.Bytes));
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var bar = new Rectangle(6, 8, Width - 13, 22);
        using (var bg = new SolidBrush(Neon.Surface)) g.FillRectangle(bg, bar);

        if (_total > 0)
        {
            var x = (float)bar.Left;
            foreach (var s in _segments.Where(s => s.Bytes > 0))
            {
                var w = (float)(bar.Width * (double)s.Bytes / _total);
                using var b = new LinearGradientBrush(new RectangleF(x, bar.Top, Math.Max(w, 1), bar.Height),
                    Color.FromArgb(230, s.Color), Color.FromArgb(120, s.Color), LinearGradientMode.Vertical);
                g.FillRectangle(b, x, bar.Top, w, bar.Height);
                using var edge = new Pen(Neon.Void, 1);
                g.DrawLine(edge, x + w, bar.Top, x + w, bar.Bottom);
                x += w;
            }
            // Hatched remainder = shrinkable slack inside the vhdx.
            if (x < bar.Right - 1)
            {
                using var hatch = new HatchBrush(HatchStyle.WideUpwardDiagonal, Color.FromArgb(70, Neon.Orange), Color.Transparent);
                g.FillRectangle(hatch, x, bar.Top, bar.Right - x, bar.Height);
            }
        }
        Neon.GlowRect(g, bar, Neon.Cyan, 2, 3);

        // Legend
        using var font = Neon.Body(8f);
        using var text = new SolidBrush(Neon.TextDim);
        var lx = bar.Left;
        var items = _segments.Select(s => (s.Label, s.Color))
            .Append(("Shrinkable slack", Neon.Orange));
        foreach (var (label, color) in items)
        {
            using var sw = new SolidBrush(color);
            g.FillRectangle(sw, lx, bar.Bottom + 14, 10, 10);
            g.DrawString(label, font, text, lx + 14, bar.Bottom + 11);
            lx += 22 + (int)g.MeasureString(label, font).Width;
        }
    }
}

/// <summary>Flat button with a neon outline that brightens on hover.</summary>
internal sealed class NeonButton : Button
{
    private bool _hover;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color Accent { get; set; } = Neon.Cyan;

    public NeonButton()
    {
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        BackColor = Neon.Void;
        ForeColor = Neon.Cyan;
        Font = Neon.Body(9f);
        Height = 34;
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Neon.Void);
        var r = new Rectangle(3, 3, Width - 7, Height - 7);
        var color = Enabled ? Accent : Neon.Grey;
        using (var fill = new SolidBrush(_hover && Enabled ? Color.FromArgb(40, color) : Neon.Surface))
        using (var path = Neon.RoundRect(r, 3))
            g.FillPath(fill, path);
        Neon.GlowRect(g, r, color, 3, _hover ? 3 : 2);
        TextRenderer.DrawText(g, Neon.Track(Text), Font, r, Enabled ? color : Neon.Grey,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }
}

/// <summary>Row of tab buttons drawn as glowing underlines.</summary>
internal sealed class TabStripBar : Control
{
    private readonly List<string> _tabs = [];
    private int _selected;
    private int _hover = -1;
    public event Action<int>? SelectedChanged;

    public TabStripBar()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw, true);
        BackColor = Color.Transparent;
        Height = 40;
        Font = Neon.Body(9f);
        Cursor = Cursors.Hand;
    }

    public void SetTabs(params string[] tabs) { _tabs.Clear(); _tabs.AddRange(tabs); Invalidate(); }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Selected
    {
        get => _selected;
        set { if (_selected == value) return; _selected = value; Invalidate(); SelectedChanged?.Invoke(value); }
    }

    public void SetBadge(int index, string? badge)
    {
        _badges[index] = badge;
        Invalidate();
    }

    private readonly Dictionary<int, string?> _badges = new();
    private readonly List<Rectangle> _hit = [];

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        _hit.Clear();
        var x = 8;
        for (var i = 0; i < _tabs.Count; i++)
        {
            var label = Neon.Track(_tabs[i]);
            if (_badges.TryGetValue(i, out var b) && b is not null) label += "  " + b;
            var size = TextRenderer.MeasureText(g, label, Font);
            var r = new Rectangle(x, 4, size.Width + 20, Height - 8);
            _hit.Add(r);
            var color = i == _selected ? Neon.Cyan : i == _hover ? Neon.Text : Neon.TextDim;
            TextRenderer.DrawText(g, label, Font, r, color, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            if (i == _selected)
                Neon.GlowLine(g, new Point(r.Left + 6, r.Bottom - 2), new Point(r.Right - 6, r.Bottom - 2), Neon.Cyan);
            x = r.Right + 6;
        }
        using var baseline = new Pen(Neon.CyanFaint);
        g.DrawLine(baseline, 0, Height - 1, Width, Height - 1);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var h = _hit.FindIndex(r => r.Contains(e.Location));
        if (h != _hover) { _hover = h; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e) { _hover = -1; Invalidate(); }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        var i = _hit.FindIndex(r => r.Contains(e.Location));
        if (i >= 0) Selected = i;
    }
}

/// <summary>Owner-drawn details ListView with dark rows, cyan header rule and click-to-sort.</summary>
internal sealed class NeonListView : ListView
{
    private int _sortColumn = -1;
    private bool _sortAsc = true;

    public NeonListView()
    {
        View = View.Details;
        FullRowSelect = true;
        OwnerDraw = true;
        BorderStyle = BorderStyle.None;
        BackColor = Neon.Surface;
        ForeColor = Neon.Text;
        Font = Neon.Body(9f);
        HeaderStyle = ColumnHeaderStyle.Clickable;
        DoubleBuffered = true;
        ShowItemToolTips = true;
    }

    /// <summary>Per-column sort key; defaults to text. Set Tag of a ListViewSubItem to an IComparable to sort by value.</summary>
    protected override void OnColumnClick(ColumnClickEventArgs e)
    {
        _sortAsc = _sortColumn == e.Column ? !_sortAsc : false;
        _sortColumn = e.Column;
        ListViewItemSorter = new Comparer(e.Column, _sortAsc);
        Sort();
        base.OnColumnClick(e);
    }

    protected override void OnDrawColumnHeader(DrawListViewColumnHeaderEventArgs e)
    {
        using (var bg = new SolidBrush(Neon.Void)) e.Graphics.FillRectangle(bg, e.Bounds);
        var text = Neon.Track(e.Header?.Text ?? "");
        if (e.ColumnIndex == _sortColumn) text += _sortAsc ? "  ▲" : "  ▼";
        using var f = Neon.Body(7.5f);
        TextRenderer.DrawText(e.Graphics, text, f, Rectangle.Inflate(e.Bounds, -6, 0), Neon.TextDim,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
        using var pen = new Pen(Neon.CyanDim);
        e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
    }

    protected override void OnDrawItem(DrawListViewItemEventArgs e) { /* rows drawn per sub-item */ }

    // ---- Optional neon tick boxes in column 0 (own implementation; native CheckBoxes don't theme) ----
    private readonly HashSet<ListViewItem> _checked = [];
    private const int BoxSize = 14;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool ShowChecks { get; set; }

    /// <summary>Rows for which this returns false cannot be ticked.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Predicate<ListViewItem>? CanCheck { get; set; }

    public event Action? ChecksChanged;

    public IReadOnlyList<ListViewItem> CheckedRows => Items.Cast<ListViewItem>().Where(_checked.Contains).ToList();

    public bool IsRowChecked(ListViewItem item) => _checked.Contains(item);

    public void SetRowChecked(ListViewItem item, bool value)
    {
        if (value && CanCheck?.Invoke(item) == false) return;
        if (value ? _checked.Add(item) : _checked.Remove(item))
        {
            Invalidate(item.Bounds);
            ChecksChanged?.Invoke();
        }
    }

    public void ClearChecks()
    {
        if (_checked.Count == 0) return;
        _checked.Clear();
        Invalidate();
        ChecksChanged?.Invoke();
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (!ShowChecks) return;
        var hit = HitTest(e.Location);
        if (hit.Item is null || hit.Item.SubItems.IndexOf(hit.SubItem!) != 0) return;
        if (e.X - hit.Item.Bounds.Left <= BoxSize + 12) SetRowChecked(hit.Item, !_checked.Contains(hit.Item));
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!ShowChecks || e.KeyCode != Keys.Space) return;
        foreach (ListViewItem i in SelectedItems) SetRowChecked(i, !_checked.Contains(i));
        e.Handled = true;
    }

    /// <summary>Stretch the last column so no unpainted (white) header area is left on the right.</summary>
    public void FillLastColumn()
    {
        if (Columns.Count == 0 || !IsHandleCreated) return;
        var used = Columns.Cast<ColumnHeader>().Take(Columns.Count - 1).Sum(c => c.Width);
        var last = Columns[^1];
        var min = last.Tag as int? ?? (int)(last.Tag = last.Width);
        last.Width = Math.Max(min, ClientSize.Width - used - 2);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _ = SetWindowTheme(Handle, "DarkMode_Explorer", null); // dark scrollbars
        FillLastColumn();
    }

    [System.Runtime.InteropServices.DllImport("uxtheme.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? appName, string? idList);

    protected override void OnResize(EventArgs e) { base.OnResize(e); FillLastColumn(); }

    protected override void OnColumnWidthChanged(ColumnWidthChangedEventArgs e)
    {
        base.OnColumnWidthChanged(e);
        if (e.ColumnIndex != Columns.Count - 1) BeginInvoke(FillLastColumn);
    }

    protected override void OnDrawSubItem(DrawListViewSubItemEventArgs e)
    {
        if (e.Item is null || e.SubItem is null) return;
        var selected = e.Item.Selected;
        var bg = selected ? Color.FromArgb(10, 44, 54) : e.ItemIndex % 2 == 0 ? Neon.Surface : Neon.SurfaceRaised;
        using (var b = new SolidBrush(bg)) e.Graphics.FillRectangle(b, e.Bounds);
        var color = e.SubItem.ForeColor == SystemColors.WindowText || e.SubItem.ForeColor.IsEmpty
            ? (e.Item.ForeColor == SystemColors.WindowText ? Neon.Text : e.Item.ForeColor)
            : e.SubItem.ForeColor;
        var textBounds = Rectangle.Inflate(e.Bounds, -6, 0);
        if (ShowChecks && e.ColumnIndex == 0)
        {
            var box = new Rectangle(e.Bounds.Left + 6, e.Bounds.Top + (e.Bounds.Height - BoxSize) / 2, BoxSize, BoxSize);
            var enabled = CanCheck?.Invoke(e.Item) != false;
            using var pen = new Pen(enabled ? Neon.Cyan : Neon.CyanFaint);
            e.Graphics.DrawRectangle(pen, box);
            if (_checked.Contains(e.Item))
            {
                using var fill = new SolidBrush(Neon.Orange);
                e.Graphics.FillRectangle(fill, Rectangle.Inflate(box, -3, -3));
            }
            textBounds = new Rectangle(box.Right + 8, e.Bounds.Top, e.Bounds.Right - box.Right - 10, e.Bounds.Height);
        }
        TextRenderer.DrawText(e.Graphics, e.SubItem.Text, Font, textBounds, color,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        if (selected && e.ColumnIndex == 0)
        {
            using var pen = new Pen(Neon.Cyan, 2);
            e.Graphics.DrawLine(pen, e.Bounds.Left + 1, e.Bounds.Top + 2, e.Bounds.Left + 1, e.Bounds.Bottom - 2);
        }
    }

    private sealed class Comparer(int column, bool ascending) : System.Collections.IComparer
    {
        public int Compare(object? x, object? y)
        {
            var a = (x as ListViewItem)?.SubItems[column];
            var b = (y as ListViewItem)?.SubItems[column];
            int c = a?.Tag is IComparable ca && b?.Tag is not null
                ? ca.CompareTo(b.Tag)
                : string.Compare(a?.Text, b?.Text, StringComparison.OrdinalIgnoreCase);
            return ascending ? c : -c;
        }
    }
}
