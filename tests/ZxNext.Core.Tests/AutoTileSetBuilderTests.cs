using ZxNext.Core.AtlasSlicer;
using ZxNext.Core.Conversion;
using ZxNext.Core.Model;
using ZxNext.Core.Project;
using ZxNext.Core.Quantization;
using Xunit;

namespace ZxNext.Core.Tests;

/// <summary>A picture of walls is made up here: an even pattern with a line along every open side and in every inner corner.</summary>
public class AutoTileSetBuilderTests
{
    private const int Size = 16;
    private static readonly MetatileBatchSettings Settings = new(DitherMode.None, StretchMode.Off, 15);
    private static readonly SourceImage Source = new() { FileName = "walls", FilePath = "", Width = 0, Height = 0 };
    private readonly ProjectState _project = new() { MetatileGridSize = 2 };

    private static (byte, byte, byte) WallPixel(byte mask, int x, int y)
    {
        bool top = y < 2, bottom = y >= Size - 2, left = x < 2, right = x >= Size - 2;
        bool Open(byte side) => (mask & side) == 0;
        var line = top && Open(AutoTiler.Up) || bottom && Open(AutoTiler.Down) || left && Open(AutoTiler.Left) || right && Open(AutoTiler.Right)
            || top && left && Open(AutoTiler.UpLeft) || top && right && Open(AutoTiler.UpRight)
            || bottom && left && Open(AutoTiler.DownLeft) || bottom && right && Open(AutoTiler.DownRight);
        return line ? ((byte)255, (byte)255, (byte)0) : (x * 3 + y * 5) % 7 < 3 ? ((byte)255, (byte)0, (byte)0) : ((byte)146, (byte)0, (byte)0);
    }

    /// <summary>In: a mask per cell, null = floor (two shades that differ from cell to cell).</summary>
    private static (byte[] Rgba, int Width, List<PixelRect> Cells) Sheet(IReadOnlyList<byte?> masks, int columns)
    {
        var width = columns * Size;
        var rgba = new byte[width * ((masks.Count + columns - 1) / columns) * Size * 4];
        var cells = new List<PixelRect>();
        for (var i = 0; i < masks.Count; i++)
        {
            var cell = new PixelRect(i % columns * Size, i / columns * Size, Size, Size);
            cells.Add(cell);
            for (var p = 0; p < Size * Size; p++)
            {
                int x = p % Size, y = p / Size;
                var (r, g, b) = masks[i] is { } mask ? WallPixel(mask, x, y) : ((byte)0, (byte)0, (byte)((x + y * i) % 5 == 0 ? 255 : 109));
                var o = ((cell.Y + y) * width + cell.X + x) * 4;
                (rgba[o], rgba[o + 1], rgba[o + 2], rgba[o + 3]) = (r, g, b, 255);
            }
        }
        return (rgba, width, cells);
    }

    private static List<byte?> SampleMasks()
    {
        var rows = AutoTiler.SampleDrawing;
        bool Filled(int col, int row) => row >= 0 && row < rows.Length && col >= 0 && col < rows[0].Length && rows[row][col] == '#';
        return Enumerable.Range(0, rows.Length * rows[0].Length).Select(i => Filled(i % rows[0].Length, i / rows[0].Length)
            ? AutoTiler.MaskAt(i % rows[0].Length, i / rows[0].Length, Filled) : (byte?)null).ToList();
    }

    [Fact]
    public void ByEdges_KnowsEveryPieceInAnyOrder()
    {
        var masks = AutoTiler.AllMasks.Select(m => (byte?)m).Concat([null, null]).ToList();
        var random = new Random(3);
        masks = masks.OrderBy(_ => random.Next()).ToList();
        var (rgba, width, cells) = Sheet(masks, 7);
        Assert.Equal(masks, new SetPictureReader(rgba, width, cells, 7).MasksByEdges(masks.IndexOf(255)));
    }

    [Fact]
    public void ByPosition_NeedsOneClickOnTheFloor()
    {
        var masks = SampleMasks();
        var columns = AutoTiler.SampleDrawing[0].Length;
        var (rgba, width, cells) = Sheet(masks, columns);
        var reader = new SetPictureReader(rgba, width, cells, columns);
        var empty = reader.FindEmpty([masks.IndexOf(null)], []);
        Assert.Equal(masks.Select(m => m is null), empty);
        Assert.Equal(masks, reader.MasksByPosition(empty));

        var first = masks.IndexOf(null);
        Assert.DoesNotContain(true, reader.FindEmpty([first], [first]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ByOutline_KnowsPipes(bool transparent)
    {
        // All 16 pipes, 6 pixels wide, bends included, and one empty cell at the end.
        const int columns = 17;
        var rgba = new byte[columns * Size * Size * 4];
        for (var i = 0; i < columns; i++)
        {
            for (var p = 0; p < Size * Size; p++)
            {
                int x = p % Size, y = p / Size;
                bool midX = x is >= 5 and < 11, midY = y is >= 5 and < 11;
                var pipe = i < 16 && (midX && midY || midX && y < 5 && (i & 1) != 0 || midY && x >= 11 && (i & 2) != 0 || midX && y >= 11 && (i & 4) != 0 || midY && x < 5 && (i & 8) != 0);
                var o = (y * columns * Size + i * Size + x) * 4;
                (rgba[o], rgba[o + 1], rgba[o + 2], rgba[o + 3]) = pipe ? ((byte)0, (byte)255, (byte)(x * 16), (byte)255) : ((byte)90, (byte)0, (byte)((x + y) % 3 * 80), (byte)(transparent ? 0 : 255));
            }
        }
        var reader = new SetPictureReader(rgba, columns * Size, Enumerable.Range(0, columns).Select(i => new PixelRect(i * Size, 0, Size, Size)).ToList(), columns);
        var expected = Enumerable.Range(0, 16)
            .Select(i => (byte?)(((i & 1) != 0 ? AutoTiler.Up : 0) | ((i & 2) != 0 ? AutoTiler.Right : 0) | ((i & 4) != 0 ? AutoTiler.Down : 0) | ((i & 8) != 0 ? AutoTiler.Left : 0)))
            .Append(null);
        Assert.Equal(expected, reader.MasksByOutline(reader.FindEmpty(transparent ? [] : [16], [])));
    }

    private (AutoTileSet Draft, Dictionary<Guid, SetPicture> Pictures) FullDraft()
    {
        var (rgba, width, cells) = Sheet(AutoTiler.AllMasks.Select(m => (byte?)m).ToList(), 47);
        var draft = new AutoTileSet { Name = "wall", Kind = MetatileKind.FourBpp, GridSize = 2, MapEdgeFilled = false };
        var pictures = new Dictionary<Guid, SetPicture>();
        for (var i = 0; i < 47; i++)
        {
            var id = Guid.NewGuid();
            pictures[id] = new SetPicture(Source, rgba, width, Size, cells[i].X, 0);
            draft.Pieces[AutoTiler.AllMasks[i]] = [new AutoTilePiece(id)];
        }
        return (draft, pictures);
    }

    /// <summary>The metatile's colours as drawn, turns included.</summary>
    private int[] Look(Guid metatileId)
    {
        var metatile = _project.Metatiles.Single(m => m.Id == metatileId);
        var look = new int[Size * Size];
        for (var c = 0; c < 4; c++)
        {
            var cell = metatile.Cells[c];
            var tile = _project.Assets.Single(a => a.Id == cell.TileAssetId);
            var signature = TileDeduplicator.SignatureOf(_project, tile);
            for (var i = 0; i < 64; i++)
            {
                var x = cell.MirrorX ^ cell.Rotate ? 7 - i % 8 : i % 8;
                var y = cell.MirrorY ? 7 - i / 8 : i / 8;
                look[(c / 2 * 8 + i / 8) * Size + c % 2 * 8 + i % 8] = signature[cell.Rotate ? x * 8 + y : y * 8 + x];
            }
        }
        return look;
    }

    [Fact]
    public void Apply_MakesEveryPieceLookLikeItsPicture_AndSecondTimeReusesAll()
    {
        var (draft, pictures) = FullDraft();
        var plan = AutoTileSetBuilder.Plan(_project, draft, pictures, Settings);
        Assert.Null(plan.Error);
        Assert.DoesNotContain(_project.Metatiles, m => !m.IsReservedBlank);

        var result = AutoTileSetBuilder.Apply(_project, draft, pictures, Settings);
        Assert.Null(result.Error);
        Assert.Equal((47, 0, plan.NewTiles.Count), (result.NewMetatiles, result.ReusedMetatiles, result.NewTiles.Count));
        foreach (var (mask, pieces) in result.Set!.Pieces)
        {
            var expected = Enumerable.Range(0, Size * Size).Select(p => WallPixel(mask, p % Size, p / Size)).Select(c => c.Item2 == 255 ? 0x1F8 : c.Item1 == 255 ? 0x1C0 : 0x100);
            Assert.Equal(expected, Look(Assert.Single(pieces).MetatileId));
        }
        Assert.Contains(_project.Metatiles, m => m.Name == "wall_rd_dr");

        var again = AutoTileSetBuilder.Apply(_project, draft, pictures, Settings);
        Assert.Equal((0, 47, 0), (again.NewMetatiles, again.ReusedMetatiles, again.NewTiles.Count));
        Assert.Equal(result.Set.Pieces.Values.SelectMany(p => p), again.Set!.Pieces.Values.SelectMany(p => p));
    }

    [Fact]
    public void TurnedTiles_AreShared()
    {
        // One 8x8 picture without symmetry in all four corners, each turned its own way.
        var rgba = new byte[Size * Size * 4];
        for (var i = 0; i < 64; i++)
        {
            int x = i % 8, y = i / 8;
            var red = y == 0 && x < 5 || x == 0 && y < 3;
            foreach (var (tx, ty) in new[] { (x, y), (8 + 7 - x, y), (x, 8 + 7 - y), (8 + 7 - y, 8 + x) })
            {
                var o = (ty * Size + tx) * 4;
                (rgba[o], rgba[o + 2], rgba[o + 3]) = ((byte)(red ? 255 : 0), (byte)(red ? 0 : 255), 255);
            }
        }
        var id = Guid.NewGuid();
        var draft = new AutoTileSet { Name = "wall", Kind = MetatileKind.FourBpp, GridSize = 2 };
        draft.Pieces[0] = [new AutoTilePiece(id)];
        var result = AutoTileSetBuilder.Apply(_project, draft, new Dictionary<Guid, SetPicture> { [id] = new(Source, rgba, Size, Size, 0, 0) }, Settings);

        Assert.Single(result.NewTiles);
        var expected = Enumerable.Range(0, Size * Size).Select(p => rgba[p * 4] == 255 ? 0x1C0 : 7);
        Assert.Equal(expected, Look(result.Set!.Pieces[0][0].MetatileId));
    }

    [Fact]
    public void Plan_Repaint_ChangesThePictureOnlyWhenAsked()
    {
        var map = MapService.Create(_project, "map", 6, 5, 2).Map!;
        var (draft, pictures) = FullDraft();
        var set = AutoTileSetBuilder.Apply(_project, draft, pictures, Settings).Set!;
        _project.AutoTileSets.Add(set);
        set.Pieces[0].Add(set.Pieces[AutoTiler.Up][0]); // a lone cell has two pictures
        var random = new Random(1);
        byte Paint(bool reroll)
        {
            foreach (var w in AutoTiler.Plan(_project, map, MetatileKind.FourBpp, [14], set, random, reroll)) map.TilemapLayer.MetatileIndices[w.Cell] = w.Value;
            return map.TilemapLayer.MetatileIndices[14];
        }

        var first = Paint(false);
        Assert.All(Enumerable.Range(0, 20), _ => Assert.Equal(first, Paint(false)));
        var rolled = Enumerable.Range(0, 400).Select(_ => Paint(true)).ToList();
        Assert.Equal(2, rolled.Distinct().Count());
        Assert.InRange(rolled.Count(v => v == first), 150, 250);
        Assert.InRange(rolled.Zip(rolled.Skip(1)).Count(p => p.First == p.Second), 150, 250); // not taking turns
    }

    [Fact]
    public void RepeatedPicture_KeepsItsCount_WhenTheSetIsBuilt()
    {
        var (draft, pictures) = FullDraft();
        var often = draft.Pieces[0][0];
        var rare = draft.Pieces[AutoTiler.Up][0];
        draft.Pieces[0] = [.. Enumerable.Repeat(often, 9), rare];

        var pieces = AutoTileSetBuilder.Apply(_project, draft, pictures, Settings).Set!.Pieces[0];

        Assert.Equal([9, 1], pieces.GroupBy(p => p).Select(g => g.Count()));
    }

    [Fact]
    public void MetatilesOfASet_AreNotUnused_AndLossesAreNamed()
    {
        var (draft, pictures) = FullDraft();
        var result = AutoTileSetBuilder.Apply(_project, draft, pictures, Settings);
        Assert.All(result.NewTiles, t => Assert.True(CascadeDeletionService.IsAssetUnused(_project, t)));
        _project.AutoTileSets.Add(result.Set!);
        Assert.All(result.NewTiles, t => Assert.False(CascadeDeletionService.IsAssetUnused(_project, t)));

        var first = _project.Metatiles.Single(m => m.Id == result.Set!.Pieces[0][0].MetatileId);
        result.Set!.Pieces[AutoTiler.Up].Add(new AutoTilePiece(first.Id));
        Assert.Equal("Set 'wall' loses 2 picture(s), 1 of its 47 pieces will be empty.", Assert.Single(AutoTiler.DescribeLosses(_project, [first])));
    }

    [Fact]
    public void ReplaceOnMaps_RedrawsOldWalls_AndFreesThem()
    {
        var map = MapService.Create(_project, "map", 6, 5, 2).Map!;
        var old = new[] { (byte)200, (byte)90 }.Select(green =>
        {
            var rgba = Enumerable.Range(0, 64).SelectMany(i => new byte[] { 0, i < 32 ? green : (byte)0, 0, 255 }).ToArray();
            var tile = AssetImporter.Import(_project, new SourceImage { FileName = "old", FilePath = "", Width = 8, Height = 8 }, rgba, AssetCategory.Tile4Bpp, AssetCategory.Tile4Bpp.ToFolderPath(), DitherMode.None).Asset!;
            return MetatileService.Create(_project, $"old_{green}", MetatileKind.FourBpp, 2, Enumerable.Range(0, 4).Select(_ => new MetatileCell { TileAssetId = tile.Id }).ToList()).Metatile!;
        }).ToList();
        int[] walls = [7, 8, 9, 13, 14, 15];
        foreach (var cell in walls) map.TilemapLayer.MetatileIndices[cell] = (byte)old[cell % 2].SortIndex;

        var (draft, pictures) = FullDraft();
        var set = AutoTileSetBuilder.Apply(_project, draft, pictures, Settings).Set!;
        _project.AutoTileSets.Add(set);
        var result = AutoTileSetBuilder.ReplaceOnMaps(_project, set, old.Select(m => m.Id).ToHashSet(), new Random(1));

        Assert.Equal((6, 1, 2, 0, 2), (result.Cells, result.Maps, result.RemovedMetatiles, result.KeptMetatiles, result.RemovedTiles.Count));
        Assert.DoesNotContain(_project.Metatiles, m => m.Name.StartsWith("old"));
        var names = map.TilemapLayer.MetatileIndices.Select(v => _project.Metatiles.Single(m => m.Kind == MetatileKind.FourBpp && m.SortIndex == v).Name).ToList();
        Assert.Equal(["wall_rd", "wall_rdl", "wall_dl", "wall_ur", "wall_url", "wall_ul"], walls.Select(w => names[w]));
        Assert.Equal(24, names.Count(n => !n.StartsWith("wall")));
    }
}
