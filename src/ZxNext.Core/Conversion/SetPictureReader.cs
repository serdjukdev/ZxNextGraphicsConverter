using ZxNext.Core.AtlasSlicer;

namespace ZxNext.Core.Conversion;

/// <summary>
/// Works out which piece of a set (see <see cref="AutoTiler"/>) each cell of a picture is.
/// By edges: compared with a solid piece, so the order of the cells does not matter.
/// By outline: a pipe or a road joins where it reaches the edge of its cell.
/// By position: from the cells around it, when the picture is a finished drawing.
/// </summary>
public sealed class SetPictureReader
{
    /// <summary>Share of pixels that may differ from the solid piece for an edge to count as joined.</summary>
    private const double MaxDifference = 0.4;

    /// <summary>The same for the middle of a cell. Strict: a piece with another pattern inside cannot be compared, guessing would put it in the wrong place.</summary>
    private const double MaxMiddleDifference = 0.05;

    /// <summary>Share of pixels in colours of the empty cells that makes a cell empty too. High: a cell with a thin pipe is mostly background.</summary>
    private const double EmptyShare = 0.95;

    private readonly uint[][] _cells;
    private readonly int _columns;
    private readonly int _size;

    /// <summary>In: the picture and the cells of the picked area, row by row, <paramref name="columns"/> in a row, square and equal.</summary>
    public SetPictureReader(byte[] rgba32, int width, IReadOnlyList<PixelRect> cells, int columns)
    {
        _columns = columns;
        _size = cells.Count == 0 ? 8 : cells[0].Width;
        _cells = cells.Select(cell =>
        {
            var pixels = new uint[_size * _size];
            for (var i = 0; i < pixels.Length; i++)
            {
                var o = ((cell.Y + i / _size) * width + cell.X + i % _size) * 4;
                pixels[i] = rgba32[o + 3] < 128 ? 0 : 0xFF000000u | (uint)(rgba32[o] << 16) | (uint)(rgba32[o + 1] << 8) | rgba32[o + 2];
            }
            return pixels;
        }).ToArray();
    }

    public int Count => _cells.Length;

    public bool IsTransparent(int cell) => _cells[cell].All(p => p == 0);

    /// <summary>Out: for each cell, the first cell with the same picture.</summary>
    public int[] FirstAlike()
    {
        var first = new Dictionary<string, int>();
        return _cells.Select((pixels, i) =>
        {
            var key = Convert.ToBase64String(System.Runtime.InteropServices.MemoryMarshal.AsBytes<uint>(pixels));
            return first.TryAdd(key, i) ? i : first[key];
        }).ToArray();
    }

    /// <summary>In: a cell filled on all sides. Out: the mask of each cell, null = not a piece of the same thing.</summary>
    public byte?[] MasksByEdges(int solidCell)
    {
        var solid = _cells[solidCell];
        int depth = Math.Max(2, _size * 3 / 16), quarter = _size / 4, far = _size - depth;
        return _cells.Select(cell =>
        {
            bool Joins(int x, int y, int width, int height) => Difference(cell, solid, x, y, width, height) <= MaxDifference;
            if (cell.All(p => p == 0) || Difference(cell, solid, _size * 5 / 16, _size * 5 / 16, _size * 3 / 8, _size * 3 / 8) > MaxMiddleDifference) return (byte?)null;

            var mask = 0;
            if (Joins(quarter, 0, _size / 2, depth)) mask |= AutoTiler.Up;
            if (Joins(far, quarter, depth, _size / 2)) mask |= AutoTiler.Right;
            if (Joins(quarter, far, _size / 2, depth)) mask |= AutoTiler.Down;
            if (Joins(0, quarter, depth, _size / 2)) mask |= AutoTiler.Left;
            if (Joins(far, 0, depth, depth)) mask |= AutoTiler.UpRight;
            if (Joins(far, far, depth, depth)) mask |= AutoTiler.DownRight;
            if (Joins(0, far, depth, depth)) mask |= AutoTiler.DownLeft;
            if (Joins(0, 0, depth, depth)) mask |= AutoTiler.UpLeft;
            return AutoTiler.Normalize((byte)mask);
        }).ToArray();
    }

    /// <summary>In: the empty cells (see <see cref="FindEmpty"/>): their colours are the background. Out: the mask of every other cell, null for the empty ones.</summary>
    public byte?[] MasksByOutline(bool[] empty)
    {
        var background = _cells.Where((_, i) => empty[i]).SelectMany(p => p).Append(0u).ToHashSet();
        int corner = Math.Max(2, _size * 3 / 16), last = _size - 1, needed = Math.Max(2, _size / 8);
        return _cells.Select((cell, i) =>
        {
            if (empty[i]) return (byte?)null;
            bool Drawn(int x, int y) => !background.Contains(cell[y * _size + x]);
            bool Reaches(Func<int, bool> drawnAt) => Enumerable.Range(corner, _size - 2 * corner).Count(drawnAt) >= needed;
            bool Fills(int x, int y) => Enumerable.Range(0, corner * corner).Count(p => Drawn(x + p % corner, y + p / corner)) * 2 > corner * corner;

            var mask = 0;
            if (Reaches(p => Drawn(p, 0))) mask |= AutoTiler.Up;
            if (Reaches(p => Drawn(last, p))) mask |= AutoTiler.Right;
            if (Reaches(p => Drawn(p, last))) mask |= AutoTiler.Down;
            if (Reaches(p => Drawn(0, p))) mask |= AutoTiler.Left;
            if (Fills(_size - corner, 0)) mask |= AutoTiler.UpRight;
            if (Fills(_size - corner, _size - corner)) mask |= AutoTiler.DownRight;
            if (Fills(0, _size - corner)) mask |= AutoTiler.DownLeft;
            if (Fills(0, 0)) mask |= AutoTiler.UpLeft;
            return AutoTiler.Normalize((byte)mask);
        }).ToArray();
    }

    /// <summary>In: which cells are empty; outside the area counts as empty. Out: the mask of every other cell, null for the empty ones.</summary>
    public byte?[] MasksByPosition(bool[] empty)
    {
        var rows = (Count + _columns - 1) / _columns;
        return Enumerable.Range(0, Count).Select(i => empty[i] ? (byte?)null : AutoTiler.MaskAt(i % _columns, i / _columns,
            (col, row) => col >= 0 && row >= 0 && col < _columns && row < rows && row * _columns + col < Count && !empty[row * _columns + col])).ToArray();
    }

    /// <summary>
    /// In: cells the user called empty and cells the user called filled. Out: every empty cell: those, the
    /// transparent ones, and the ones drawn mostly in the same colours, spreading from one to the next.
    /// </summary>
    public bool[] FindEmpty(IReadOnlyCollection<int> emptyCells, IReadOnlyCollection<int> filledCells)
    {
        var alike = FirstAlike();
        var filled = filledCells.Select(c => alike[c]).ToHashSet();
        var empty = new bool[Count];
        var colors = new HashSet<uint>();

        void Mark(int cell)
        {
            empty[cell] = true;
            colors.UnionWith(_cells[cell]);
        }

        for (var i = 0; i < Count; i++)
        {
            if (!filled.Contains(alike[i]) && IsTransparent(i)) empty[i] = true;
        }
        foreach (var cell in emptyCells.Where(c => !filled.Contains(alike[c]))) Mark(cell);

        for (var found = colors.Count > 0; found;)
        {
            found = false;
            for (var i = 0; i < Count; i++)
            {
                if (empty[i] || filled.Contains(alike[i]) || _cells[i].Count(colors.Contains) < EmptyShare * _cells[i].Length) continue;
                Mark(i);
                found = true;
            }
        }
        return empty;
    }

    private double Difference(uint[] a, uint[] b, int x, int y, int width, int height)
    {
        var different = 0;
        for (var row = y; row < y + height; row++)
        {
            for (var col = x; col < x + width; col++)
            {
                if (a[row * _size + col] != b[row * _size + col]) different++;
            }
        }
        return different / (double)(width * height);
    }
}
