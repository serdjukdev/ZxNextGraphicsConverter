using ZxNext.Core.Conversion;
using ZxNext.Core.Model;
using ZxNext.Core.Project;
using Xunit;

namespace ZxNext.Core.Tests;

public class MetatileTurnServiceTests
{
    private static GraphicsAsset AddTile(ProjectState project, AssetCategory category, int seed)
    {
        var tile = new GraphicsAsset
        {
            Name = $"tile{seed}", Category = category, Width = 8, Height = 8, FolderPath = category.ToFolderPath(), SortIndex = seed,
            PackedPixelData = Enumerable.Range(0, category == AssetCategory.Tile8Bpp ? 64 : 32).Select(i => (byte)(i + seed * 50)).ToArray()
        };
        project.Assets.Add(tile);
        return tile;
    }

    private static Metatile AddMetatile(ProjectState project, MetatileKind kind, int gridSize, Func<int, MetatileCell> cell) =>
        MetatileService.Create(project, "m", kind, gridSize, Enumerable.Range(0, gridSize * gridSize).Select(cell).ToList()).Metatile!;

    /// <summary>What every pixel shows: for 4bpp the tile and the point in it, for 8bpp the byte.</summary>
    private static List<string> Picture(ProjectState project, Metatile metatile)
    {
        var size = metatile.GridSize * 8;
        return Enumerable.Range(0, size * size).Select(i =>
        {
            int x = i % size, y = i / size;
            var cell = metatile.Cells[y / 8 * metatile.GridSize + x / 8];
            var (tx, ty) = TileTurn.SourceOf(TileTurn.Of(cell.MirrorX, cell.MirrorY, cell.Rotate), x % 8, y % 8, 8);
            return metatile.Kind == MetatileKind.FourBpp
                ? $"{cell.TileAssetId} {tx} {ty} {cell.PaletteSlotOverride}"
                : project.Assets.Single(a => a.Id == cell.TileAssetId).PackedPixelData[ty * 8 + tx].ToString();
        }).ToList();
    }

    [Theory]
    [InlineData(MetatileKind.FourBpp, 2)]
    [InlineData(MetatileKind.FourBpp, 4)]
    [InlineData(MetatileKind.EightBpp, 2)]
    [InlineData(MetatileKind.EightBpp, 4)]
    public void Turn_MovesEveryPixel(MetatileKind kind, int gridSize)
    {
        foreach (var turn in Enum.GetValues<PictureTurn>())
        {
            var project = new ProjectState();
            var category = kind == MetatileKind.FourBpp ? AssetCategory.Tile4Bpp : AssetCategory.Tile8Bpp;
            var tiles = Enumerable.Range(1, 4).Select(i => AddTile(project, category, i)).ToList();
            var metatile = AddMetatile(project, kind, gridSize, i => new MetatileCell
            {
                TileAssetId = tiles[i % 4].Id, MirrorX = (i & 1) != 0, MirrorY = (i & 2) != 0, Rotate = i % 3 == 0, PaletteSlotOverride = i % 5
            });
            var (id, index) = (metatile.Id, metatile.SortIndex);
            var before = Picture(project, metatile);

            var created = MetatileTurnService.Turn(project, metatile, turn);

            var size = gridSize * 8;
            var expected = Enumerable.Range(0, size * size).Select(i =>
            {
                int x = i % size, y = i / size;
                return turn switch
                {
                    PictureTurn.RotateClockwise => before[(size - 1 - x) * size + y],
                    PictureTurn.MirrorHorizontally => before[y * size + size - 1 - x],
                    _ => before[(size - 1 - y) * size + x]
                };
            });
            Assert.Equal(expected, Picture(project, metatile));
            Assert.Equal((id, index), (metatile.Id, metatile.SortIndex));
            Assert.Equal(kind == MetatileKind.FourBpp ? 0 : 4, created.Count);
        }
    }

    [Fact]
    public void EightBpp_FourRotations_ComeBackToTheOldTiles_AndRememberTheTurn()
    {
        var project = new ProjectState();
        var tile = AddTile(project, AssetCategory.Tile8Bpp, 1);
        var metatile = AddMetatile(project, MetatileKind.EightBpp, 2, _ => new MetatileCell { TileAssetId = tile.Id });
        for (var i = 1; i <= 4; i++)
        {
            Assert.Equal(i < 4 ? 1 : 0, MetatileTurnService.Turn(project, metatile, PictureTurn.RotateClockwise).Count);
            // A re-quantize cuts the original piece again and turns it by SourceTurn: it must give the same picture.
            var shown = project.Assets.Single(a => a.Id == metatile.Cells[0].TileAssetId);
            Assert.Equal(shown.PackedPixelData, TileTurn.Apply(tile.PackedPixelData, 1, shown.SourceTurn));
        }
        Assert.All(metatile.Cells, c => Assert.Equal(tile.Id, c.TileAssetId));
    }

    [Fact]
    public void CopyNextTo_PutsTheCopyAfterIt_AndMapsKeepTheirMetatiles()
    {
        var project = new ProjectState();
        var tile = AddTile(project, AssetCategory.Tile4Bpp, 1);
        var first = AddMetatile(project, MetatileKind.FourBpp, 2, _ => new MetatileCell { TileAssetId = tile.Id, MirrorX = true });
        var second = AddMetatile(project, MetatileKind.FourBpp, 2, _ => new MetatileCell { TileAssetId = tile.Id });
        var map = MapService.Create(project, "map", 2, 1, 2).Map!;
        map.TilemapLayer.MetatileIndices[0] = (byte)first.SortIndex;
        map.TilemapLayer.MetatileIndices[1] = (byte)second.SortIndex;

        var copy = MetatileTurnService.CopyNextTo(project, first).Metatile!;
        MetatileTurnService.Turn(project, copy, PictureTurn.RotateClockwise);

        Assert.Equal(first.SortIndex + 1, copy.SortIndex);
        Assert.Equal(first.SortIndex + 2, second.SortIndex);
        Assert.Equal([(byte)first.SortIndex, (byte)second.SortIndex], map.TilemapLayer.MetatileIndices);
        Assert.All(first.Cells, c => Assert.True(c is { MirrorX: true, Rotate: false }));
        Assert.NotEqual(first.Name, copy.Name);
    }
}
