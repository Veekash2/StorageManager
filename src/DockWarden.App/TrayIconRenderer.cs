using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using DockWarden.App.Theme;
using DockWarden.Core.Docker;
using DockWarden.Core.Monitoring;

namespace DockWarden.App;

/// <summary>
/// Draws the tray icon: a glowing ring in the health colour (green / amber / red by vhdx size and host
/// free space) around a dark disc. When the engine is not usable a small grey or orange notch is cut in.
/// </summary>
internal static class TrayIconRenderer
{
    public static Icon Render(HealthLevel level, EngineState engine, int size)
    {
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            var color = Neon.ForLevel(level);
            var pad = Math.Max(1, size / 16f);
            var ring = new RectangleF(pad, pad, size - 2 * pad - 1, size - 2 * pad - 1);

            using (var disc = new SolidBrush(Neon.Void)) g.FillEllipse(disc, ring);
            using (var halo = new Pen(Color.FromArgb(90, color), size / 6f)) g.DrawEllipse(halo, ring);
            using (var core = new Pen(color, size / 10f)) g.DrawEllipse(core, ring);

            // Inner "data disk" core.
            var inner = RectangleF.Inflate(ring, -size * 0.27f, -size * 0.27f);
            using (var fill = new SolidBrush(Color.FromArgb(200, color))) g.FillEllipse(fill, inner);

            if (engine != EngineState.Running)
            {
                var badge = engine is EngineState.NotResponding or EngineState.Error ? Neon.Orange : Neon.Grey;
                var b = size * 0.42f;
                var r = new RectangleF(size - b, size - b, b, b);
                using var bg = new SolidBrush(Neon.Void);
                g.FillEllipse(bg, RectangleF.Inflate(r, 1, 1));
                using var br = new SolidBrush(badge);
                g.FillEllipse(br, r);
            }
        }
        var hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone(); // owns its own copy, so the handle can be freed now
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}
