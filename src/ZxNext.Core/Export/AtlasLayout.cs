namespace ZxNext.Core.Export;

/// <summary>Grid of equal cells packed into a power-of-two picture, for "Save atlas as PNG...".</summary>
public readonly record struct AtlasLayout(int Columns, int Rows, int Width, int Height)
{
    /// <summary>
    /// In: cell count and cell size. Out: the smallest power-of-two width x height holding every cell,
    /// row by row; on equal area the squarer one, then the wider one.
    /// </summary>
    public static AtlasLayout Compute(int cellCount, int cellWidth, int cellHeight)
    {
        if (cellCount <= 0 || cellWidth <= 0 || cellHeight <= 0) return new AtlasLayout(0, 0, 0, 0);

        AtlasLayout? best = null;
        for (var width = NextPowerOfTwo(cellWidth); ; width *= 2)
        {
            var columns = width / cellWidth;
            var rows = (cellCount + columns - 1) / columns;
            var height = NextPowerOfTwo(rows * cellHeight);
            var candidate = new AtlasLayout(columns, rows, width, height);

            if (best is not { } b || IsBetter(candidate, b)) best = candidate;
            if (columns >= cellCount) break; // one row already: wider only adds empty space
        }
        return best!.Value;
    }

    private static bool IsBetter(AtlasLayout a, AtlasLayout b)
    {
        var areaA = (long)a.Width * a.Height;
        var areaB = (long)b.Width * b.Height;
        if (areaA != areaB) return areaA < areaB;
        var skewA = Math.Abs(a.Width - a.Height);
        var skewB = Math.Abs(b.Width - b.Height);
        if (skewA != skewB) return skewA < skewB;
        return a.Width > b.Width;
    }

    private static int NextPowerOfTwo(int value)
    {
        var result = 1;
        while (result < value) result *= 2;
        return result;
    }
}
