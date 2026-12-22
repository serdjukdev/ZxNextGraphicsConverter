using ZxNext.Core.Conversion;
using ZxNext.Core.Model;
using ZxNext.Core.Project;
using ZxNext.Core.Quantization;
using Xunit;

namespace ZxNext.Core.Tests;

public class RemovedMetatileTests
{
    private const int Red = 7 << 6, Green = 7 << 3, Blue = 7;

    /// <summary>An 8x8 tile, <paramref name="left"/> on the left half and <paramref name="right"/> on the right (9-bit colours).</summary>
    private static GraphicsAsset Tile(ProjectState project, int left, int right)
    {
        var rgba = new byte[8 * 8 * 4];
        for (var i = 0; i < 64; i++)
        {
            var c = i % 8 < 4 ? left : right;
            rgba[i * 4] = (byte)((c >> 6 & 7) * 255 / 7);
            rgba[i * 4 + 1] = (byte)((c >> 3 & 7) * 255 / 7);
            rgba[i * 4 + 2] = (byte)((c & 7) * 255 / 7);
            rgba[i * 4 + 3] = 255;
        }
        var source = new SourceImage { FileName = $"t{left}_{right}", FilePath = "", Width = 8, Height = 8 };
        var result = AssetImporter.Import(project, source, rgba, AssetCategory.Tile4Bpp, AssetCategory.Tile4Bpp.ToFolderPath(), DitherMode.None);
        Assert.True(result.Success, result.Error);
        return result.Asset!;
    }

    private static Metatile Create(ProjectState project, string name, GraphicsAsset tile, bool mirrorX = false)
    {
        var cells = Enumerable.Range(0, 4).Select(_ => new MetatileCell { TileAssetId = tile.Id, MirrorX = mirrorX }).ToList();
        var result = MetatileService.Create(project, name, MetatileKind.FourBpp, 2, cells);
        Assert.True(result.Success, result.Error);
        return result.Metatile!;
    }

    private static MapAsset Map(ProjectState project, int gridSize)
    {
        var result = MapService.Create(project, "level", 4, 3, gridSize);
        Assert.True(result.Success, result.Error);
        return result.Map!;
    }

    [Fact]
    public void Delete_RemembersPictureAndCells_AndSurvivesSaveAndLoad()
    {
        var project = new ProjectState { MetatileGridSize = 2 };
        var map = Map(project, 2);
        var wall = Create(project, "wall", Tile(project, Red, Green), mirrorX: true);
        map.TilemapLayer.MetatileIndices[1] = map.TilemapLayer.MetatileIndices[6] = (byte)wall.SortIndex;

        MetatileService.DeleteCascading(project, wall);

        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ProjectService.FileExtension);
        try
        {
            ProjectService.Save(project, path);
            foreach (var removed in new[] { Assert.Single(map.RemovedMetatiles), Assert.Single(ProjectService.Load(path).Maps[0].RemovedMetatiles) })
            {
                Assert.Equal((wall.Id, "wall", 16), (removed.MetatileId, removed.Name, removed.PixelSize));
                Assert.Equal([1, 6], removed.Cells);
                Assert.Equal((Green, Red), (removed.Pixels[0], removed.Pixels[7])); // mirrored
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void LaterDelete_TakesOverTheCell()
    {
        var project = new ProjectState { MetatileGridSize = 2 };
        var map = Map(project, 2);
        var wall = Create(project, "wall", Tile(project, Red, Green));
        var floor = Create(project, "floor", Tile(project, Blue, Green));
        map.TilemapLayer.MetatileIndices[0] = map.TilemapLayer.MetatileIndices[1] = (byte)wall.SortIndex;
        MetatileService.DeleteCascading(project, wall);
        map.TilemapLayer.MetatileIndices[1] = (byte)floor.SortIndex;
        MetatileService.DeleteCascading(project, floor);

        Assert.Equal([0], map.RemovedMetatiles.Single(r => r.Name == "wall").Cells);
        Assert.Equal([1], map.RemovedMetatiles.Single(r => r.Name == "floor").Cells);
    }

    [Fact]
    public void Resize_MovesTheCells_AndDropsThoseCutOff()
    {
        var project = new ProjectState { MetatileGridSize = 2 };
        var map = Map(project, 2);
        var wall = Create(project, "wall", Tile(project, Red, Green));
        map.TilemapLayer.MetatileIndices[0] = map.TilemapLayer.MetatileIndices[5] = (byte)wall.SortIndex;
        MetatileService.DeleteCascading(project, wall);

        map.ApplyResizePlan(MapResizeCalculator.Plan(map, 3, 2, -1, -1, 0, 0));

        Assert.Equal([0], Assert.Single(map.RemovedMetatiles).Cells); // was (1,1)
    }

    [Fact]
    public void OneByOneMap_KeepsEachCellsOwnMirror()
    {
        var project = new ProjectState { MetatileGridSize = 1 };
        var map = Map(project, 1);
        var tile = Tile(project, Red, Green);
        var wall = project.Metatiles.FirstOrDefault(m => m.Cells[0].TileAssetId == tile.Id)
            ?? MetatileService.Create(project, "wall", MetatileKind.FourBpp, 1, [new MetatileCell { TileAssetId = tile.Id }]).Metatile!;
        map.TilemapLayer.MetatileIndices[0] = map.TilemapLayer.MetatileIndices[1] = (byte)wall.SortIndex;
        map.TilemapLayer.CellAttributes[1] = CellAttributePacking.Pack(true, false, false, null);

        CascadeDeletionService.ExecuteAssetDeletion(project, [tile], CascadeDeletionService.PlanAssetDeletion(project, [tile]));

        Assert.Equal(2, map.RemovedMetatiles.Count);
        Assert.Equal(Red, map.RemovedMetatiles.Single(r => r.Cells[0] == 0).Pixels[0]);
        Assert.Equal(Green, map.RemovedMetatiles.Single(r => r.Cells[0] == 1).Pixels[0]);
    }
}
