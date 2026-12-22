using ZxNext.Core.Conversion;
using ZxNext.Core.Model;
using ZxNext.Core.Project;
using ZxNext.Core.Quantization;
using Xunit;

namespace ZxNext.Core.Tests;

public class MetatileBatchReplacerTests
{
    private static readonly MetatileBatchSettings Settings = new(DitherMode.None, StretchMode.Off, 15);
    private static readonly SourceImage Sheet = new() { FileName = "sheet", FilePath = "", Width = 0, Height = 0 };

    /// <summary>Colour number 1..511 as RGB that converts back to itself; 0 = transparent.</summary>
    private static (byte R, byte G, byte B, byte A) Rgb(int c) =>
        ((byte)((c >> 6 & 7) * 255 / 7), (byte)((c >> 3 & 7) * 255 / 7), (byte)((c & 7) * 255 / 7), (byte)(c == 0 ? 0 : 255));

    /// <summary>A sheet of 16x16 pictures in one row, each made of four solid 8x8 tiles.</summary>
    private static (byte[] Rgba, int Width) Row(params int[][] pictures)
    {
        var width = pictures.Length * 16;
        var rgba = new byte[width * 16 * 4];
        for (var y = 0; y < 16; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var o = (y * width + x) * 4;
                (rgba[o], rgba[o + 1], rgba[o + 2], rgba[o + 3]) = Rgb(pictures[x / 16][y / 8 * 2 + x % 16 / 8]);
            }
        }
        return (rgba, width);
    }

    private static MetatilePicture Picture(Metatile metatile, (byte[] Rgba, int Width) sheet, int cell) =>
        new(metatile, Sheet, sheet.Rgba, sheet.Width, 16, cell * 16, 0);

    private static GraphicsAsset Tile(ProjectState project, int color, AssetCategory category = AssetCategory.Tile4Bpp)
    {
        var rgba = Enumerable.Range(0, 64).SelectMany(_ => { var c = Rgb(color); return new[] { c.R, c.G, c.B, c.A }; }).ToArray();
        var source = new SourceImage { FileName = $"t{color}", FilePath = "", Width = 8, Height = 8 };
        var result = AssetImporter.Import(project, source, rgba, category, category.ToFolderPath(), DitherMode.None);
        Assert.True(result.Success, result.Error);
        return result.Asset!;
    }

    private static Metatile Create(ProjectState project, string name, params GraphicsAsset[] tiles)
    {
        var kind = tiles[0].Category == AssetCategory.Tile4Bpp ? MetatileKind.FourBpp : MetatileKind.EightBpp;
        var result = MetatileService.Create(project, name, kind, tiles.Length == 1 ? 1 : 2, tiles.Select(t => new MetatileCell { TileAssetId = t.Id }).ToList());
        Assert.True(result.Success);
        return result.Metatile!;
    }

    private static int[] Colors(ProjectState project, Metatile metatile) => metatile.Cells
        .Select(c => (int)TileDeduplicator.SignatureOf(project, project.Assets.Single(a => a.Id == c.TileAssetId))[0])
        .Select(c => c == 0xFFFF ? 0 : c).ToArray();

    private static int TileCount(ProjectState project) => project.Assets.Count(a => !a.IsReservedBlank);

    [Theory]
    [InlineData(AssetCategory.Tile4Bpp)]
    [InlineData(AssetCategory.Tile8Bpp)]
    public void Pairs_ShareEqualTiles_FreeUnusedOnes_AndLeaveOthersAlone(AssetCategory category)
    {
        var project = new ProjectState { MetatileGridSize = 2 };
        var t = Enumerable.Range(1, 9).Select(c => Tile(project, c, category)).ToArray();
        var wall1 = Create(project, "wall_1", t[0], t[1], t[2], t[3]);
        var wall2 = Create(project, "wall_2", t[4], t[5], t[6], t[7]);
        var other = Create(project, "other", t[3], t[3], t[8], t[8]);
        wall1.Cells[0].MirrorX = true;
        var index = wall1.SortIndex;

        // New: colours 100, 101, the project's own 9, one transparent; wall_2 repeats 100.
        var sheet = Row([100, 101, 9, 0], [100, 100, 100, 101]);
        MetatilePicture[] pictures = [Picture(wall1, sheet, 0), Picture(wall2, sheet, 1)];

        var plan = MetatileBatchReplacer.Plan(project, pictures, Settings);
        Assert.Equal([1, 2, 3, 4], Colors(project, wall1)); // the plan changed nothing
        Assert.Equal(9, TileCount(project));

        var result = MetatileBatchReplacer.Apply(project, pictures, Settings);

        Assert.True(result.Success, result.Error);
        Assert.Equal((plan.Replaced.Count, plan.Created.Count, plan.Removed.Count, plan.FreeTileSlots),
            (result.Replaced.Count, result.Created.Count, result.Removed.Count, result.FreeTileSlots));
        Assert.Equal([100, 101, 9, 0], Colors(project, wall1));
        Assert.Equal([100, 100, 100, 101], Colors(project, wall2));
        Assert.Equal([4, 4, 9, 9], Colors(project, other));
        Assert.Equal(index, wall1.SortIndex);
        Assert.Equal(4, TileCount(project)); // 4 and 9 of 'other', new 100 and 101
        Assert.Equal((2, 0, 5), (result.Replaced.Count, result.Created.Count, result.Removed.Count));
    }

    [Fact]
    public void FullTileSet_CanStillBeSwappedWhole()
    {
        var project = new ProjectState { MetatileGridSize = 2 };
        var tiles = Enumerable.Range(1, 240).Select(c => Tile(project, c)).ToArray();
        var metatiles = tiles.Chunk(4).Select((c, i) => Create(project, $"m{i}", c)).ToList();

        var sheet = Row(Enumerable.Range(0, 60).Select(i => new[] { 256 + i * 4, 257 + i * 4, 258 + i * 4, 259 + i * 4 }).ToArray());
        var result = MetatileBatchReplacer.Apply(project, metatiles.Select((m, i) => Picture(m, sheet, i)).ToList(), Settings);

        Assert.True(result.Success, result.Error);
        Assert.Equal(240, result.Replaced.Count);
        Assert.Equal([492, 493, 494, 495], Colors(project, metatiles[59]));
    }

    [Fact]
    public void NoRoom_ChangesNothing()
    {
        var project = new ProjectState { MetatileGridSize = 2 };
        var tiles = Enumerable.Range(1, 200).Select(c => Tile(project, c)).ToArray();
        // 254 tiles used elsewhere (colours repeat), so nothing can be freed.
        for (var i = 0; i < 54; i++) Tile(project, i + 1);
        var metatile = Create(project, "a", tiles[0], tiles[1], tiles[2], tiles[3]);
        Create(project, "b", tiles[0], tiles[1], tiles[2], tiles[3]);
        var before = project.Assets.ToList();

        var result = MetatileBatchReplacer.Apply(project, [Picture(metatile, Row([210, 211, 212, 213]), 0)], Settings);

        Assert.False(result.Success);
        Assert.Contains("slots", result.Error);
        Assert.Equal(before, project.Assets);
        Assert.Equal([1, 2, 3, 4], Colors(project, metatile));
    }

    [Fact]
    public void LockedAndAnimatedTiles_Stay_AndSamePictureIsNoChange()
    {
        var project = new ProjectState { MetatileGridSize = 2 };
        var t = Enumerable.Range(1, 4).Select(c => Tile(project, c)).ToArray();
        t[0].IsLocked = true;
        project.TileAnimations.Add(new TileAnimation { FolderPath = "x", TargetTileIds = [t[1].Id] });
        var metatile = Create(project, "a", t);

        var same = MetatileBatchReplacer.Apply(project, [Picture(metatile, Row([1, 2, 3, 4]), 0)], Settings);
        Assert.Equal((0, 0), (same.MetatilesChanged, same.CellsLeavingAnimation));
        Assert.Equal(t.Select(a => a.Id), metatile.Cells.Select(c => c.TileAssetId));

        var result = MetatileBatchReplacer.Apply(project, [Picture(metatile, Row([50, 51, 52, 53]), 0)], Settings);
        Assert.True(result.Success, result.Error);
        Assert.Equal(1, result.CellsLeavingAnimation);
        Assert.Contains(project.Assets, a => a.Id == t[0].Id);
        Assert.Contains(project.Assets, a => a.Id == t[1].Id);
        Assert.Equal([50, 51, 52, 53], Colors(project, metatile));
    }

    [Fact]
    public void OneByOneProject_KeepsOneTilePerMetatile()
    {
        var project = new ProjectState { MetatileGridSize = 1 };
        Tile(project, 1);
        Tile(project, 2);
        var metatiles = project.Metatiles.Where(m => !m.IsReservedBlank).ToList();
        var ids = metatiles.Select(m => m.Cells[0].TileAssetId).ToList();
        Assert.Equal(2, metatiles.Count);

        var result = MetatileBatchReplacer.Apply(project, metatiles.Select(m => Picture(m, Row([70, 70, 70, 70]), 0)).ToList(), Settings);

        Assert.True(result.Success, result.Error);
        Assert.Equal(ids, metatiles.Select(m => m.Cells[0].TileAssetId));
        Assert.Equal(2, project.Metatiles.Count(m => !m.IsReservedBlank));
        Assert.All(metatiles, m => Assert.Equal([70], Colors(project, m)));
    }
}
