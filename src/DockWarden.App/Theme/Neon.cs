using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using DockWarden.Core.Monitoring;

namespace DockWarden.App.Theme;

/// <summary>
/// Neon-grid look: near-black surfaces, a faint cyan grid, glowing cyan edges, orange for warnings.
/// Fonts are Windows' built-in Bahnschrift (falls back to Segoe UI).
/// </summary>
internal static class Neon
{
    public static readonly Color Void = Color.FromArgb(4, 7, 10);
    public static readonly Color Surface = Color.FromArgb(9, 15, 21);
    public static readonly Color SurfaceRaised = Color.FromArgb(13, 22, 30);
    public static readonly Color Grid = Color.FromArgb(12, 38, 46);
    public static readonly Color Cyan = Color.FromArgb(0, 229, 255);
    public static readonly Color CyanDim = Color.FromArgb(0, 120, 140);
    public static readonly Color CyanFaint = Color.FromArgb(0, 60, 72);
    public static readonly Color Text = Color.FromArgb(214, 248, 255);
    public static readonly Color TextDim = Color.FromArgb(110, 160, 172);
    public static readonly Color Orange = Color.FromArgb(255, 138, 31);
    public static readonly Color Green = Color.FromArgb(61, 255, 140);
    public static readonly Color Amber = Color.FromArgb(255, 184, 0);
    public static readonly Color Red = Color.FromArgb(255, 59, 59);
    public static readonly Color Grey = Color.FromArgb(120, 130, 138);

    public static Color ForLevel(HealthLevel level) => level switch
    {
        HealthLevel.Green => Green,
        HealthLevel.Amber => Amber,
        HealthLevel.Red => Red,
        _ => Grey,
    };

    private static string? _family;

    private static string Family(string preferred)
    {
        using var fonts = new System.Drawing.Text.InstalledFontCollection();
        return fonts.Families.Any(f => f.Name.Equals(preferred, StringComparison.OrdinalIgnoreCase))
            ? preferred
            : "Segoe UI";
    }

    public static Font Body(float size = 9.75f, FontStyle style = FontStyle.Regular) =>
        new(_family ??= Family("Bahnschrift"), size, style);

    public static Font Light(float size) => new(Family("Bahnschrift Light"), size);

    public static Font Heading(float size) => new(Family("Bahnschrift SemiBold"), size);

    public static Font Mono(float size = 9f) => new("Consolas", size);

    /// <summary>Spaced capitals, e.g. "VHDX ON DISK" → "V H D X  O N  D I S K" style tracking.</summary>
    public static string Track(string text) =>
        string.Join(" ", text.ToUpperInvariant().ToCharArray());

    public static void PaintGrid(Graphics g, Rectangle area, int step = 28)
    {
        g.Clear(Void);
        using var minor = new Pen(Color.FromArgb(60, Grid));
        using var major = new Pen(Color.FromArgb(140, Grid));
        var i = 0;
        for (var x = area.Left; x < area.Right; x += step, i++)
            g.DrawLine(i % 4 == 0 ? major : minor, x, area.Top, x, area.Bottom);
        i = 0;
        for (var y = area.Top; y < area.Bottom; y += step, i++)
            g.DrawLine(i % 4 == 0 ? major : minor, area.Left, y, area.Right, y);

        // Horizon glow along the bottom edge.
        var horizon = new Rectangle(area.Left, area.Bottom - 90, area.Width, 90);
        using var glow = new LinearGradientBrush(horizon, Color.FromArgb(0, Cyan), Color.FromArgb(28, Cyan), LinearGradientMode.Vertical);
        g.FillRectangle(glow, horizon);
    }

    /// <summary>Draws a rounded-corner neon outline: several passes with falling alpha for the glow.</summary>
    public static void GlowRect(Graphics g, Rectangle r, Color color, int radius = 6, int glow = 4)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        for (var i = glow; i >= 1; i--)
        {
            using var pen = new Pen(Color.FromArgb(18 + (glow - i) * 6, color), i * 2 + 1);
            using var path = RoundRect(r, radius);
            g.DrawPath(pen, path);
        }
        using var core = new Pen(color, 1.4f);
        using var corePath = RoundRect(r, radius);
        g.DrawPath(core, corePath);
    }

    public static void GlowLine(Graphics g, Point a, Point b, Color color, int glow = 3)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        for (var i = glow; i >= 1; i--)
        {
            using var pen = new Pen(Color.FromArgb(22 + (glow - i) * 10, color), i * 2 + 1);
            g.DrawLine(pen, a, b);
        }
        using var core = new Pen(color, 1.2f);
        g.DrawLine(core, a, b);
    }

    public static GraphicsPath RoundRect(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        if (radius <= 0) { path.AddRectangle(r); return path; }
        var d = radius * 2;
        path.AddArc(r.Left, r.Top, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>Dark title bar on Windows 10 1809+ / 11.</summary>
    public static void UseDarkTitleBar(Form form)
    {
        form.HandleCreated += (_, _) =>
        {
            var on = 1;
            _ = DwmSetWindowAttribute(form.Handle, 20, ref on, sizeof(int));
            var caption = ColorTranslator.ToWin32(Void);
            _ = DwmSetWindowAttribute(form.Handle, 35, ref caption, sizeof(int)); // caption colour (Win11)
            var border = ColorTranslator.ToWin32(CyanDim);
            _ = DwmSetWindowAttribute(form.Handle, 34, ref border, sizeof(int)); // border colour (Win11)
        };
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}

/// <summary>Context menu renderer to match the theme.</summary>
internal sealed class NeonMenuRenderer() : ToolStripProfessionalRenderer(new NeonMenuColors())
{
    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? (e.Item.Selected ? Neon.Cyan : Neon.Text) : Neon.TextDim;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        var y = e.Item.Height / 2;
        using var pen = new Pen(Neon.CyanFaint);
        e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
    }

    private sealed class NeonMenuColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Neon.Surface;
        public override Color ImageMarginGradientBegin => Neon.Surface;
        public override Color ImageMarginGradientMiddle => Neon.Surface;
        public override Color ImageMarginGradientEnd => Neon.Surface;
        public override Color MenuBorder => Neon.CyanDim;
        public override Color MenuItemBorder => Neon.Cyan;
        public override Color MenuItemSelected => Color.FromArgb(10, 40, 48);
        public override Color MenuItemSelectedGradientBegin => Color.FromArgb(10, 40, 48);
        public override Color MenuItemSelectedGradientEnd => Color.FromArgb(10, 40, 48);
        public override Color SeparatorDark => Neon.CyanFaint;
        public override Color SeparatorLight => Neon.CyanFaint;
    }
}
