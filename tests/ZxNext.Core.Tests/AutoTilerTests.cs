using ZxNext.Core.Conversion;
using ZxNext.Core.Model;
using ZxNext.Core.Project;
using Xunit;

namespace ZxNext.Core.Tests;

public class AutoTilerTests
{
    private readonly ProjectState _project = new() { MetatileGridSize = 2 };

    private Metatile NewMetatile(string name)
    {
        var blank = ReservedBlankAssetService.EnsureBlankTile(_project, AssetCategory.Tile4Bpp);
        return MetatileService.Create(_project, name, MetatileKind.FourBpp, 2,
            Enumerable.Range(0, 4).Select(_ => new MetatileCell { TileAssetId = blank.Id }).ToList()).Metatile!;
    }

    /// <summary>A set where every mask has its own metatile, named "name_mask".</summary>
    private AutoTileSet FullSet(string name, bool edge = false)
    {
        var set = new AutoTileSet { Name = name, Kind = MetatileKind.FourBpp, GridSize = 2, MapEdgeFilled = edge };
        foreach (var mask in AutoTiler.AllMasks) set.Pieces[mask] = [new AutoTilePiece(NewMetatile($"{name}_{mask}").Id)];
        _project.AutoTileSets.Add(set);
        return set;
    }

    private MapAsset NewMap(int width, int height) => MapService.Create(_project, $"map{_project.Maps.Count}", width, height, 2).Map!;

    private void Paint(MapAsset map, AutoTileSet? set, params int[] cells)
    {
        foreach (var w in AutoTiler.Plan(_project, map, MetatileKind.FourBpp, cells, set, new Random(1))) map.TilemapLayer.MetatileIndices[w.Cell] = w.Value;
    }

    private string At(MapAsset map, int cell) =>
        _project.Metatiles.Single(m => m.Kind == MetatileKind.FourBpp && m.SortIndex == map.TilemapLayer.MetatileIndices[cell]).Name;

    private static int[] Drawn(string[] rows) =>
        rows.SelectMany((r, y) => r.Select((c, x) => (c, Cell: y * r.Length + x))).Where(p => p.c == '#').Select(p => p.Cell).ToArray();

    /// <summary>Every filled cell shows the piece of its own surroundings.</summary>
    private void AssertRight(MapAsset map, AutoTileSet set)
    {
        bool Filled(int col, int row) => col < 0 || row < 0 || col >= map.Width || row >= map.Height
            ? set.MapEdgeFilled : At(map, row * map.Width + col).StartsWith(set.Name + "_");
        for (var i = 0; i < map.Width * map.Height; i++)
        {
            if (Filled(i % map.Width, i / map.Width)) Assert.Equal($"{set.Name}_{AutoTiler.MaskAt(i % map.Width, i / map.Width, Filled)}", At(map, i));
        }
    }

    [Fact]
    public void SampleDrawing_HasAll47Masks()
    {
        var rows = AutoTiler.SampleDrawing;
        bool Filled(int col, int row) => row >= 0 && row < rows.Length && col >= 0 && col < rows[0].Length && rows[row][col] == '#';
        Assert.Equal(47, AutoTiler.AllMasks.Count);
        Assert.Equal(AutoTiler.AllMasks, Drawn(rows).Select(c => AutoTiler.MaskAt(c % rows[0].Length, c / rows[0].Length, Filled)).Distinct().Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PaintingAndErasingInAnyOrder_KeepsEveryPieceRight(bool edge)
    {
        var set = FullSet("wall", edge);
        var map = NewMap(12, 9);
        var random = new Random(7);
        for (var i = 0; i < 300; i++)
        {
            Paint(map, random.Next(3) == 0 ? null : set, random.Next(12 * 9));
            if (i % 20 == 0) AssertRight(map, set);
        }
        AssertRight(map, set);
    }

    [Fact]
    public void TwoSets_EachHaveTheirOwnEdge()
    {
        var brick = FullSet("brick");
        var stone = FullSet("stone");
        var map = NewMap(6, 5);
        Paint(map, brick, Enumerable.Range(0, 30).ToArray());
        Paint(map, stone, 14, 15);
        AssertRight(map, brick);
        AssertRight(map, stone);
    }

    [Fact]
    public void PiecePlacedByHand_StaysUntilItsSurroundingsChange()
    {
        var set = FullSet("wall");
        var map = NewMap(6, 1);
        Paint(map, set, 0, 1, 2);
        map.TilemapLayer.MetatileIndices[0] = map.TilemapLayer.MetatileIndices[2];
        var byHand = At(map, 0);
        Paint(map, set, 3);
        Assert.Equal(byHand, At(map, 0));
        Paint(map, null, 1);
        Assert.Equal("wall_0", At(map, 0));
    }

    [Fact]
    public void MissingPiece_UsesTheMostAlike_AndVariantsThatFitStay()
    {
        var set = FullSet("wall");
        set.Pieces.Remove(AutoTiler.Right);
        set.Pieces[AutoTiler.Left].Add(new AutoTilePiece(NewMetatile("wall_extra").Id));
        Assert.Equal(set.Pieces[0], AutoTiler.Resolve(set, AutoTiler.Right));

        var map = NewMap(6, 1);
        Paint(map, set, 0, 1);
        var end = At(map, 1);
        for (var i = 0; i < 20; i++) Paint(map, set, 1);
        Assert.Equal(end, At(map, 1));
        Assert.DoesNotContain(AutoTiler.Plan(_project, map, MetatileKind.FourBpp, [2], new AutoTileSet { Name = "empty", Kind = MetatileKind.FourBpp, GridSize = 2 }, new Random(1)), w => w.Cell == 2);
    }

    [Fact]
    public void Learn_FindsEveryPieceOfADrawnArea()
    {
        var set = FullSet("wall");
        var rows = AutoTiler.SampleDrawing;
        var map = NewMap(rows[0].Length, rows.Length);
        Paint(map, set, Drawn(rows));

        var learned = new AutoTileSet { Name = "learned", Kind = MetatileKind.FourBpp, GridSize = 2, MapEdgeFilled = false };
        var filled = set.Pieces.Values.SelectMany(p => p).Select(p => p.MetatileId).ToHashSet();
        Assert.Equal(47, AutoTiler.Learn(_project, learned, map, 0, 0, map.Width, map.Height, filled));
        foreach (var mask in AutoTiler.AllMasks) Assert.Equal(set.Pieces[mask], learned.Pieces[mask]);
        Assert.Equal(0, AutoTiler.Learn(_project, learned, map, 0, 0, map.Width, map.Height, filled));
    }

    [Fact]
    public void SaveAndLoad_KeepTheSet_AndDeletingAMetatileLeavesIt()
    {
        var set = FullSet("wall");
        var gone = _project.Metatiles.Single(m => m.Name == "wall_0");
        MetatileService.DeleteCascading(_project, gone);
        Assert.Equal(46, set.Pieces.Count);

        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ProjectService.FileExtension);
        try
        {
            ProjectService.Save(_project, path);
            var loaded = Assert.Single(ProjectService.Load(path).AutoTileSets);
            Assert.Equal((set.Id, "wall", MetatileKind.FourBpp, 2, false), (loaded.Id, loaded.Name, loaded.Kind, loaded.GridSize, loaded.MapEdgeFilled));
            Assert.Equal(set.Pieces.Keys, loaded.Pieces.Keys);
            Assert.Equal(set.Pieces.Values.SelectMany(p => p), loaded.Pieces.Values.SelectMany(p => p));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
