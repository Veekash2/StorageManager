namespace DockWarden.Core.Storage;

public readonly record struct TreemapRect(double X, double Y, double W, double H)
{
    public double Area => W * H;
    public bool Contains(double x, double y) => x >= X && y >= Y && x < X + W && y < Y + H;
    public TreemapRect Inset(double left, double top, double right, double bottom) =>
        new(X + left, Y + top, Math.Max(0, W - left - right), Math.Max(0, H - top - bottom));
}

/// <summary>Squarified treemap (Bruls, Huizing, van Wijk). Input sizes should be sorted largest first.</summary>
public static class TreemapLayout
{
    public static TreemapRect[] Squarify(IReadOnlyList<long> sizes, TreemapRect bounds)
    {
        var n = sizes.Count;
        var result = new TreemapRect[n];
        double total = 0;
        foreach (var s in sizes) if (s > 0) total += s;
        if (n == 0 || total <= 0 || bounds.W <= 0 || bounds.H <= 0) return result;

        var scale = bounds.Area / total;
        var areas = new double[n];
        for (var k = 0; k < n; k++) areas[k] = Math.Max(0, sizes[k]) * scale;

        var rect = bounds;
        var i = 0;
        while (i < n && areas[i] > 0)
        {
            var side = Math.Min(rect.W, rect.H);
            if (side <= 0) break;
            var j = i;
            double sum = 0, worst = double.MaxValue, min = double.MaxValue, max = 0;
            while (j < n && areas[j] > 0)
            {
                var a = areas[j];
                var nSum = sum + a;
                var nMin = Math.Min(min, a);
                var nMax = Math.Max(max, a);
                var w = Math.Max(side * side * nMax / (nSum * nSum), nSum * nSum / (side * side * nMin));
                if (j > i && w > worst) break;
                worst = w; sum = nSum; min = nMin; max = nMax; j++;
            }

            var thick = sum / side;
            if (rect.W >= rect.H)
            {
                var y = rect.Y;
                for (var k = i; k < j; k++)
                {
                    var h = areas[k] / thick;
                    result[k] = new TreemapRect(rect.X, y, thick, h);
                    y += h;
                }
                rect = new TreemapRect(rect.X + thick, rect.Y, Math.Max(0, rect.W - thick), rect.H);
            }
            else
            {
                var x = rect.X;
                for (var k = i; k < j; k++)
                {
                    var w = areas[k] / thick;
                    result[k] = new TreemapRect(x, rect.Y, w, thick);
                    x += w;
                }
                rect = new TreemapRect(rect.X, rect.Y + thick, rect.W, Math.Max(0, rect.H - thick));
            }
            i = j;
        }
        return result;
    }
}
