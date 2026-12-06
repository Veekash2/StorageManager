using System.Drawing.Drawing2D;
using DockWarden.App.Theme;
using DockWarden.Core.Storage;
using DockWarden.Core.Util;

namespace DockWarden.App.Storage;

/// <summary>Nested squarified treemap of one folder. Click selects, double-click a folder to zoom in.</summary>
internal sealed class TreemapView : Control
{
    private const int MaxDepth = 14;
    private const int MaxCells = 12000;
    private readonly List<(RectangleF R, object Item, int Depth)> _cells = [];
    private readonly ToolTip _tip = new() { InitialDelay = 300, ReshowDelay = 100 };
    private DirNode? _dir;
    private Bitmap? _cache;
    private object? _hover;
    private object? _highlight;

    public event Action<object>? ItemClicked;
    public event Action<DirNode>? ZoomRequested;
    public event Action<object, Point>? ItemContextMenu;

    public TreemapView()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        BackColor = Neon.Void;
        Font = Neon.Body(8f);
    }

    public DirNode? Folder => _dir;

    public void ShowFolder(DirNode? dir, object? highlight = null)
    {
        _dir = dir;
        _highlight = highlight;
        Rebuild();
    }

    public void Highlight(object? item) { _highlight = item; Invalidate(); }

    public void Rebuild()
    {
        _cache?.Dispose();
        _cache = null;
        _cells.Clear();
        Invalidate();
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); Rebuild(); }

    private void LayoutCells(DirNode dir, TreemapRect bounds, int depth)
    {
        var entries = StorageItems.Entries(dir, depth == 1 ? 400 : 120);
        var rects = TreemapLayout.Squarify(entries.Select(x => x.Size).ToList(), bounds);
        for (var i = 0; i < entries.Count; i++)
        {
            var r = rects[i];
            if (r.W < 1 || r.H < 1) continue;
            var item = entries[i].Item;
            _cells.Add((new RectangleF((float)r.X, (float)r.Y, (float)r.W, (float)r.H), item, depth));
            if (_cells.Count > MaxCells) return;
            if (item is DirNode d && depth < MaxDepth && r.W >= 40 && r.H >= 30 && d.Size > 0)
                LayoutCells(d, r.Inset(2, 15, 2, 2), depth + 1);
        }
    }

    private void Render()
    {
        _cache = new Bitmap(Math.Max(1, Width), Math.Max(1, Height));
        using var g = Graphics.FromImage(_cache);
        g.Clear(Neon.Void);
        _cells.Clear();
        if (_dir is null || _dir.Size <= 0)
        {
            TextRenderer.DrawText(g, _dir is null ? "Scan a drive or folder to see its treemap." : "Empty folder.", Neon.Body(10f), ClientRectangle, Neon.TextDim,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }
        LayoutCells(_dir, new TreemapRect(0, 0, Width, Height), 1);
        g.SmoothingMode = SmoothingMode.None;
        using var border = new Pen(Neon.Void);
        foreach (var (r, item, depth) in _cells)
        {
            var color = StorageItems.ColorOf(item);
            if (item is DirNode)
            {
                using var fill = new SolidBrush(Color.FromArgb(Math.Min(90, 14 + depth * 6), color));
                g.FillRectangle(fill, r);
                using var edge = new Pen(Color.FromArgb(90, color));
                g.DrawRectangle(edge, r.X, r.Y, r.Width - 1, r.Height - 1);
                if (r.Width > 46 && r.Height > 14)
                    TextRenderer.DrawText(g, $"{StorageItems.NameOf(item)}  {ByteSize.Format(((DirNode)item).Size)}", Font,
                        Rectangle.Round(new RectangleF(r.X + 3, r.Y + 1, r.Width - 6, 13)), Neon.Text,
                        TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
                continue;
            }
            if (item is MoreItems)
            {
                using var hatch = new HatchBrush(HatchStyle.LightUpwardDiagonal, Neon.CyanFaint, Neon.Surface);
                g.FillRectangle(hatch, r);
                g.DrawRectangle(border, r.X, r.Y, r.Width, r.Height);
                continue;
            }
            // Files: soft "cushion" gradient so neighbouring tiles read as separate blocks.
            if (r.Width >= 3 && r.Height >= 3)
            {
                using var lg = new LinearGradientBrush(new RectangleF(r.X - 1, r.Y - 1, r.Width + 2, r.Height + 2),
                    Lighten(color, 0.25f), Darken(color, 0.55f), LinearGradientMode.ForwardDiagonal);
                g.FillRectangle(lg, r);
            }
            else
            {
                using var b = new SolidBrush(Darken(color, 0.3f));
                g.FillRectangle(b, r);
            }
            g.DrawRectangle(border, r.X, r.Y, r.Width, r.Height);
            if (r.Width > 70 && r.Height > 28)
                TextRenderer.DrawText(g, $"{StorageItems.NameOf(item)}\n{ByteSize.Format(((FileRef)item).File.Size)}", Font,
                    Rectangle.Round(new RectangleF(r.X + 3, r.Y + 2, r.Width - 6, r.Height - 4)), Color.FromArgb(4, 7, 10),
                    TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak);
        }
    }

    private static Color Lighten(Color c, float f) => Color.FromArgb(c.R + (int)((255 - c.R) * f), c.G + (int)((255 - c.G) * f), c.B + (int)((255 - c.B) * f));
    private static Color Darken(Color c, float f) => Color.FromArgb((int)(c.R * (1 - f)), (int)(c.G * (1 - f)), (int)(c.B * (1 - f)));

    protected override void OnPaint(PaintEventArgs e)
    {
        if (_cache is null || _cache.Size != ClientSize) Render();
        e.Graphics.DrawImageUnscaled(_cache!, 0, 0);
        Outline(e.Graphics, _highlight, Neon.Orange);
        Outline(e.Graphics, _hover, Neon.Cyan);
    }

    private void Outline(Graphics g, object? item, Color color)
    {
        if (item is null) return;
        foreach (var (r, it, _) in _cells)
        {
            if (!Equals(it, item)) continue;
            using var p = new Pen(color, 2);
            g.DrawRectangle(p, r.X + 1, r.Y + 1, Math.Max(1, r.Width - 2), Math.Max(1, r.Height - 2));
            return;
        }
    }

    private object? HitTest(Point p)
    {
        for (var i = _cells.Count - 1; i >= 0; i--)
            if (_cells[i].R.Contains(p)) return _cells[i].Item;
        return null;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var hit = HitTest(e.Location);
        if (Equals(hit, _hover)) return;
        _hover = hit;
        Invalidate();
        if (hit is null) { _tip.Hide(this); return; }
        var size = hit switch { DirNode d => d.Size, FileRef f => f.File.Size, MoreItems m => m.Bytes, _ => 0 };
        _tip.SetToolTip(this, $"{StorageItems.PathOf(hit) ?? StorageItems.NameOf(hit)}\n{ByteSize.Format(size)}" +
                              (hit is FileRef fr ? $"  ·  {FileCategories.Of(fr.File.Extension)}" : ""));
    }

    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = null; Invalidate(); }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        var hit = HitTest(e.Location);
        if (hit is null) return;
        if (e.Button == MouseButtons.Right) ItemContextMenu?.Invoke(hit, e.Location);
        else { _highlight = hit; Invalidate(); ItemClicked?.Invoke(hit); }
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        switch (HitTest(e.Location))
        {
            case DirNode d: ZoomRequested?.Invoke(d); break;
            case FileRef f: ZoomRequested?.Invoke(f.Dir); break;
            case MoreItems m: ZoomRequested?.Invoke(m.Dir); break;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _cache?.Dispose(); _tip.Dispose(); }
        base.Dispose(disposing);
    }
}
