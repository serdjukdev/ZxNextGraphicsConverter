using System.Numerics;
using ZxNext.Core.Model;
using ZxNext.Core.Project;

namespace ZxNext.Core.Conversion;

/// <summary>One map cell to write.</summary>
public readonly record struct AutoTileWrite(int Cell, byte Value, byte Attribute);

/// <summary>
/// Picks the pieces of an <see cref="AutoTileSet"/> by the 8 cells around. A mask has one bit per filled
/// neighbour, clockwise from up. A diagonal counts only when both sides next to it are filled: 47 masks remain.
/// </summary>
public static class AutoTiler
{
    public const byte Up = 1, UpRight = 2, Right = 4, DownRight = 8, Down = 16, DownLeft = 32, Left = 64, UpLeft = 128;

    /// <summary>Bit and offset of every neighbour.</summary>
    public static readonly (byte Bit, int Dx, int Dy)[] Neighbours =
    [
        (Up, 0, -1), (UpRight, 1, -1), (Right, 1, 0), (DownRight, 1, 1), (Down, 0, 1), (DownLeft, -1, 1), (Left, -1, 0), (UpLeft, -1, -1)
    ];

    private static readonly (byte Corner, byte Sides)[] Corners =
        [(UpRight, Up | Right), (DownRight, Down | Right), (DownLeft, Down | Left), (UpLeft, Up | Left)];

    /// <summary>A drawing that has every one of the 47 masks at least once, nothing around it.</summary>
    public static readonly string[] SampleDrawing =
    [
        ".###.#..#..#.#",
        "##.#..#######.",
        ".####.#.#..##.",
        "#.##.##.#.####",
        "############.#",
        ".###.#########",
        "##.#####.#.###",
        ".####.######.#",
        "##.#...#..#.#."
    ];

    /// <summary>All 47 masks, in order.</summary>
    public static readonly IReadOnlyList<byte> AllMasks = Enumerable.Range(0, 256).Select(m => Normalize((byte)m)).Distinct().Order().ToList();

    /// <summary>Drops the diagonals that change nothing.</summary>
    public static byte Normalize(byte mask)
    {
        foreach (var (corner, sides) in Corners)
        {
            if ((mask & sides) != sides) mask &= (byte)~corner;
        }
        return mask;
    }

    /// <summary>In: a cell and a test for "is this cell filled", also asked about cells outside the area. Out: its mask.</summary>
    public static byte MaskAt(int col, int row, Func<int, int, bool> isFilled)
    {
        var mask = 0;
        foreach (var (bit, dx, dy) in Neighbours)
        {
            if (isFilled(col + dx, row + dy)) mask |= bit;
        }
        return Normalize((byte)mask);
    }

    /// <summary>Out: the pictures for a mask; when it is not set, those of the most alike mask that is. Sides weigh more than corners. Empty for an empty set.</summary>
    public static IReadOnlyList<AutoTilePiece> Resolve(AutoTileSet set, byte mask)
    {
        if (set.Pieces.TryGetValue(mask, out var exact) && exact.Count > 0) return exact;
        const int sides = Up | Right | Down | Left;
        return set.Pieces
            .Where(p => p.Value.Count > 0)
            .OrderBy(p => BitOperations.PopCount((uint)((p.Key ^ mask) & sides)) * 5 + BitOperations.PopCount((uint)((p.Key ^ mask) & ~sides & 0xFF)))
            .Select(p => p.Value)
            .FirstOrDefault() ?? [];
    }

    /// <summary>Out: for each value a map cell can hold, the set its metatile belongs to, or null.</summary>
    public static AutoTileSet?[] SetsByValue(ProjectState project, MetatileKind kind, int gridSize)
    {
        var result = new AutoTileSet?[256];
        var values = ValuesById(project, kind, gridSize);
        foreach (var set in project.AutoTileSets.Where(s => s.Kind == kind && s.GridSize == gridSize))
        {
            foreach (var piece in set.Pieces.Values.SelectMany(p => p))
            {
                if (values.TryGetValue(piece.MetatileId, out var value)) result[value] ??= set;
            }
        }
        return result;
    }

    /// <summary>True when a set has this metatile in one of its pieces: it is needed even if no map shows it yet.</summary>
    public static bool IsInSet(ProjectState project, Guid metatileId) =>
        project.AutoTileSets.Any(s => s.Pieces.Values.Any(pieces => pieces.Any(p => p.MetatileId == metatileId)));

    /// <summary>In: metatiles about to be deleted. Out: a line for each set that loses pictures, for the confirmation.</summary>
    public static List<string> DescribeLosses(ProjectState project, IEnumerable<Metatile> metatiles)
    {
        var ids = metatiles.Select(m => m.Id).ToHashSet();
        var lines = new List<string>();
        foreach (var set in project.AutoTileSets)
        {
            var lost = set.Pieces.Values.Sum(pieces => pieces.Distinct().Count(p => ids.Contains(p.MetatileId)));
            if (lost == 0) continue;
            var emptied = set.Pieces.Values.Count(pieces => pieces.Count > 0 && pieces.All(p => ids.Contains(p.MetatileId)));
            lines.Add($"Set '{set.Name}' loses {lost} picture(s), {emptied} of its {set.Pieces.Count} pieces will be empty.");
        }
        return lines;
    }

    /// <summary>
    /// In: cells to fill with <paramref name="set"/>, or to blank when it is null. Out: every cell to write:
    /// those, plus the cells around them whose surroundings changed, each with a piece of its own set.
    /// A piece that already fits stays, so nothing reshuffles; a neighbour whose surroundings did not change
    /// is left alone, even if it was placed by hand. With <paramref name="reroll"/> painted cells
    /// that fit already get one of their pictures at random again. The map is not changed here.
    /// </summary>
    public static List<AutoTileWrite> Plan(ProjectState project, MapAsset map, MetatileKind kind, IReadOnlyCollection<int> cells, AutoTileSet? set, Random random, bool reroll = false)
    {
        var layer = kind == MetatileKind.FourBpp ? map.TilemapLayer : map.TileLayer8Bpp;
        var hasAttributes = kind == MetatileKind.FourBpp && map.MetatileGridSize == 1;
        var blank = (byte)ReservedBlankAssetService.EnsureBlankMetatile(project, kind, map.MetatileGridSize).SortIndex;
        var sets = SetsByValue(project, kind, map.MetatileGridSize);
        var values = ValuesById(project, kind, map.MetatileGridSize);
        var painted = cells.ToHashSet();
        var writes = new List<AutoTileWrite>();

        AutoTileSet? Before(int cell) => sets[layer.MetatileIndices[cell]];
        AutoTileSet? After(int cell) => painted.Contains(cell) ? set : Before(cell);
        byte Mask(int cell, AutoTileSet own, Func<int, AutoTileSet?> setAt) => MaskAt(cell % map.Width, cell / map.Width, (col, row) =>
            col < 0 || row < 0 || col >= map.Width || row >= map.Height ? own.MapEdgeFilled : setAt(row * map.Width + col) == own);

        void Place(int cell, AutoTileSet own)
        {
            var fitting = Resolve(own, Mask(cell, own, After)).Where(p => values.ContainsKey(p.MetatileId)).ToList();
            if (fitting.Count == 0) return;
            var attribute = hasAttributes ? layer.CellAttributes[cell] : (byte)0;
            bool IsThere(AutoTilePiece p) => values[p.MetatileId] == layer.MetatileIndices[cell] && (!hasAttributes || p.Attribute == attribute);
            if (!(reroll && painted.Contains(cell)) && fitting.Any(IsThere)) return;
            var pick = fitting[random.Next(fitting.Count)];
            writes.Add(new AutoTileWrite(cell, values[pick.MetatileId], hasAttributes ? pick.Attribute : (byte)0));
        }

        var around = new HashSet<int>();
        foreach (var cell in painted)
        {
            if (set is null) writes.Add(new AutoTileWrite(cell, blank, 0));
            else Place(cell, set);

            foreach (var (_, dx, dy) in Neighbours)
            {
                int col = cell % map.Width + dx, row = cell / map.Width + dy;
                if (col < 0 || row < 0 || col >= map.Width || row >= map.Height) continue;
                var next = row * map.Width + col;
                if (!painted.Contains(next)) around.Add(next);
            }
        }
        foreach (var cell in around)
        {
            if (Before(cell) is { } own && Mask(cell, own, Before) != Mask(cell, own, After)) Place(cell, own);
        }
        return writes;
    }

    /// <summary>
    /// In: an area of the map that is already drawn right, and which metatiles in it are filled (the rest is
    /// empty). Adds to <paramref name="set"/> what each filled cell shows, under its mask. Cells around the
    /// area are looked at too. Out: how many pictures were added.
    /// </summary>
    public static int Learn(ProjectState project, AutoTileSet set, MapAsset map, int col0, int row0, int width, int height, IReadOnlySet<Guid> filled)
    {
        var layer = set.Kind == MetatileKind.FourBpp ? map.TilemapLayer : map.TileLayer8Bpp;
        var hasAttributes = set.Kind == MetatileKind.FourBpp && map.MetatileGridSize == 1;
        var ids = ValuesById(project, set.Kind, map.MetatileGridSize).Where(v => filled.Contains(v.Key)).ToDictionary(v => v.Value, v => v.Key);
        bool IsFilled(int col, int row) => col < 0 || row < 0 || col >= map.Width || row >= map.Height
            ? set.MapEdgeFilled
            : ids.ContainsKey(layer.MetatileIndices[row * map.Width + col]);

        var added = 0;
        for (var row = row0; row < row0 + height; row++)
        {
            for (var col = col0; col < col0 + width; col++)
            {
                var cell = row * map.Width + col;
                if (!ids.TryGetValue(layer.MetatileIndices[cell], out var id)) continue;
                var piece = new AutoTilePiece(id, hasAttributes ? layer.CellAttributes[cell] : (byte)0);
                var mask = MaskAt(col, row, IsFilled);
                if (!set.Pieces.TryGetValue(mask, out var pieces)) set.Pieces[mask] = pieces = [];
                if (pieces.Contains(piece)) continue;
                pieces.Add(piece);
                added++;
            }
        }
        return added;
    }

    private static Dictionary<Guid, byte> ValuesById(ProjectState project, MetatileKind kind, int gridSize) =>
        project.Metatiles.Where(m => m.Kind == kind && m.GridSize == gridSize).ToDictionary(m => m.Id, m => (byte)m.SortIndex);
}
