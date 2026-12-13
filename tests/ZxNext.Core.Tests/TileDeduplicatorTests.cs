using ZxNext.Core.Conversion;
using ZxNext.Core.Model;
using ZxNext.Core.Project;
using ZxNext.Core.Quantization;
using Xunit;

namespace ZxNext.Core.Tests;

public class TileDeduplicatorTests
{
    private static byte[] Solid(byte r, byte g, byte b)
    {
        var rgba = new byte[8 * 8 * 4];
        for (var i = 0; i < 64; i++)
        {
            rgba[i * 4] = r;
            rgba[i * 4 + 1] = g;
            rgba[i * 4 + 2] = b;
            rgba[i * 4 + 3] = 255;
        }
        return rgba;
    }

    private static GraphicsAsset Import(ProjectState project, string name, byte[] rgba, AssetCategory category = AssetCategory.Tile8Bpp)
    {
        var source = new SourceImage { FileName = name, FilePath = $"C:\\fake\\{name}.png", Width = 8, Height = 8 };
        var result = AssetImporter.Import(project, source, rgba, category, category.ToFolderPath(), DitherMode.None);
        Assert.True(result.Success, result.Error);
        return result.Asset!;
    }

    private static Metatile AddMetatile(ProjectState project, MetatileKind kind, params Guid[] tileIds)
    {
        var metatile = new Metatile
        {
            Name = $"m{project.Metatiles.Count}",
            Kind = kind,
            GridSize = 2,
            Cells = tileIds.Select(id => new MetatileCell { TileAssetId = id }).ToList(),
            SortIndex = project.Metatiles.Count
        };
        project.Metatiles.Add(metatile);
        return metatile;
    }

    [Fact]
    public void IdenticalTiles_MergeIntoOldest_AndMetatileCellsFollow()
    {
        var project = new ProjectState { MetatileGridSize = 2 };
        var a = Import(project, "a", Solid(255, 0, 0));
        var b = Import(project, "b", Solid(0, 255, 0));
        var a2 = Import(project, "a2", Solid(255, 0, 0));
        var metatile = AddMetatile(project, MetatileKind.EightBpp, a.Id, b.Id, a2.Id, a2.Id);

        var groups = TileDeduplicator.FindGroups(project, project.Assets.Where(x => x.Category == AssetCategory.Tile8Bpp));
        var removed = TileDeduplicator.Apply(project, groups);

        Assert.Equal([a2.Id], removed.Select(x => x.Id));
        Assert.DoesNotContain(project.Assets, x => x.Id == a2.Id);
        Assert.Equal([a.Id, b.Id, a.Id, a.Id], metatile.Cells.Select(c => c.TileAssetId));
    }

    [Fact]
    public void LockedTile_IsNeverRemoved_AndIsKeptInsteadOfAnOlderCopy()
    {
        var project = new ProjectState { MetatileGridSize = 2 };
        var a = Import(project, "a", Solid(255, 0, 0));
        var locked = Import(project, "locked", Solid(255, 0, 0));
        locked.IsLocked = true;

        var groups = TileDeduplicator.FindGroups(project, project.Assets.Where(x => x.Category == AssetCategory.Tile8Bpp));

        var group = Assert.Single(groups);
        Assert.Equal(locked.Id, group.Keeper.Id);
        Assert.Equal([a.Id], group.Duplicates.Select(x => x.Id));
    }

    [Fact]
    public void FourBppTiles_InDifferentSlots_WithSameColours_Match()
    {
        var project = new ProjectState { MetatileGridSize = 2 };
        var a = Import(project, "a", Solid(255, 0, 0), AssetCategory.Tile4Bpp);
        var a2 = Import(project, "a2", Solid(255, 0, 0), AssetCategory.Tile4Bpp);

        var groups = TileDeduplicator.FindGroups(project, project.Assets.Where(x => x.Category == AssetCategory.Tile4Bpp));

        var group = Assert.Single(groups);
        Assert.Equal(a.Id, group.Keeper.Id);
        Assert.Equal([a2.Id], group.Duplicates.Select(x => x.Id));
    }

    [Fact]
    public void AnimationTargets_AndFrames_AreLeftAlone()
    {
        var project = new ProjectState { MetatileGridSize = 2 };
        var a = Import(project, "a", Solid(255, 0, 0), AssetCategory.Tile4Bpp);
        var target = Import(project, "target", Solid(255, 0, 0), AssetCategory.Tile4Bpp);
        project.TileAnimations.Add(new TileAnimation { FolderPath = "x", TargetTileIds = [target.Id] });

        var groups = TileDeduplicator.FindGroups(project, project.Assets.Where(x => x.Category == AssetCategory.Tile4Bpp));

        Assert.Empty(groups);
        Assert.Contains(project.Assets, x => x.Id == a.Id);
    }

    [Fact]
    public void OnlyGroupsWith_LimitsToTouchedTiles()
    {
        var project = new ProjectState { MetatileGridSize = 2 };
        Import(project, "a", Solid(255, 0, 0));
        Import(project, "a2", Solid(255, 0, 0));
        var b = Import(project, "b", Solid(0, 255, 0));
        Import(project, "b2", Solid(0, 255, 0));

        var groups = TileDeduplicator.FindGroups(project, project.Assets.Where(x => x.Category == AssetCategory.Tile8Bpp), new HashSet<Guid> { b.Id });

        var group = Assert.Single(groups);
        Assert.Equal(b.Id, group.Keeper.Id);
    }
}
