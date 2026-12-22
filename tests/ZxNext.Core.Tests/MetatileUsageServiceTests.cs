using ZxNext.Core.Conversion;
using ZxNext.Core.Model;
using ZxNext.Core.Project;
using Xunit;

namespace ZxNext.Core.Tests;

public class MetatileUsageServiceTests
{
    private static Metatile Create(ProjectState project, string name, MetatileKind kind, Guid tileId) =>
        MetatileService.Create(project, name, kind, 2,
            Enumerable.Range(0, 4).Select(_ => new MetatileCell { TileAssetId = tileId }).ToList()).Metatile!;

    [Theory]
    [InlineData(MetatileKind.FourBpp)]
    [InlineData(MetatileKind.EightBpp)]
    public void UsedMetatiles_ArePlacedOnesSetOnesAndBlank_OfTheirOwnLayer(MetatileKind kind)
    {
        var project = new ProjectState();
        var placed = Create(project, "placed", kind, Guid.NewGuid());
        var inSet = Create(project, "in_set", kind, Guid.NewGuid());
        var loose = Create(project, "loose", kind, Guid.NewGuid());
        var otherKind = kind == MetatileKind.FourBpp ? MetatileKind.EightBpp : MetatileKind.FourBpp;
        var other = Create(project, "other", otherKind, Guid.NewGuid());
        var map = MapService.Create(project, "map", 2, 2, 2).Map!;
        var layer = kind == MetatileKind.FourBpp ? map.TilemapLayer : map.TileLayer8Bpp;
        layer.MetatileIndices[0] = (byte)placed.SortIndex;
        var set = new AutoTileSet { Name = "wall", Kind = kind, GridSize = 2 };
        set.Pieces[0] = [new AutoTilePiece(inSet.Id)];
        project.AutoTileSets.Add(set);

        var used = MetatileUsageService.FindUsedMetatiles(project, kind);

        Assert.Contains(placed.Id, used);
        Assert.Contains(inSet.Id, used);
        Assert.DoesNotContain(loose.Id, used);
        Assert.DoesNotContain(other.Id, used);
        Assert.Contains(project.Metatiles.Single(m => m.Kind == kind && m.IsReservedBlank).Id, used);
        Assert.DoesNotContain(other.Id, MetatileUsageService.FindUsedMetatiles(project, otherKind));
    }

    [Fact]
    public void TilesInMetatiles_CountsUnplacedMetatilesToo()
    {
        var project = new ProjectState();
        var tileId = Guid.NewGuid();
        Create(project, "loose", MetatileKind.FourBpp, tileId);

        var tiles = MetatileUsageService.FindTilesInMetatiles(project);

        Assert.Contains(tileId, tiles);
        Assert.DoesNotContain(Guid.NewGuid(), tiles);
    }
}
