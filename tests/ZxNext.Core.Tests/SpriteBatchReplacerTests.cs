using ZxNext.Core.Conversion;
using ZxNext.Core.Model;
using ZxNext.Core.Project;
using ZxNext.Core.Quantization;
using Xunit;

namespace ZxNext.Core.Tests;

public class SpriteBatchReplacerTests
{
    private static readonly SourceImage Sheet = new() { FileName = "sheet", FilePath = "", Width = 0, Height = 0 };

    /// <summary>16x16 pictures in one row. Each uses the given number of colours, starting at the given one (1..511).</summary>
    private static (byte[] Rgba, int Width) Row(params (int First, int Count)[] pictures)
    {
        var width = pictures.Length * 16;
        var rgba = new byte[width * 16 * 4];
        for (var y = 0; y < 16; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var (first, count) = pictures[x / 16];
                var c = first + (y * 16 + x % 16) % count;
                var o = (y * width + x) * 4;
                rgba[o] = (byte)((c >> 6 & 7) * 255 / 7);
                rgba[o + 1] = (byte)((c >> 3 & 7) * 255 / 7);
                rgba[o + 2] = (byte)((c & 7) * 255 / 7);
                rgba[o + 3] = 255;
            }
        }
        return (rgba, width);
    }

    private static GraphicsAsset Sprite(ProjectState project, string name, AssetCategory category, int first, int count = 1)
    {
        var source = new SourceImage { FileName = name, FilePath = "", Width = 16, Height = 16 };
        var result = AssetImporter.Import(project, source, Row((first, count)).Rgba, category, category.ToFolderPath() + "/hero", DitherMode.None);
        Assert.True(result.Success, result.Error);
        return result.Asset!;
    }

    private static SpritePicture Picture(GraphicsAsset sprite, (byte[] Rgba, int Width) sheet, int cell) =>
        new(sprite, Sheet, sheet.Rgba, sheet.Width, 16, cell * 16, 0);

    private static int FirstColor(ProjectState project, Guid id) =>
        TileDeduplicator.SignatureOf(project, project.Assets.Single(a => a.Id == id))[0];

    [Theory]
    [InlineData(AssetCategory.Sprite4Bpp)]
    [InlineData(AssetCategory.Sprite8Bpp)]
    public void Apply_KeepsTheSprite_AndLeavesOthersAlone(AssetCategory category)
    {
        var project = new ProjectState();
        var a = Sprite(project, "hero_1", category, 1);
        var b = Sprite(project, "hero_2", category, 2);
        var other = Sprite(project, "other", category, 3);
        a.IsMapRepresentative = true;
        a.IsLocked = true;
        var sheet = Row((100, 1), (101, 1));

        var result = SpriteBatchReplacer.Apply(project, [Picture(a, sheet, 0), Picture(b, sheet, 1)], 15);

        Assert.True(result.Success, result.Error);
        Assert.Equal((100, 101, 3), (FirstColor(project, a.Id), FirstColor(project, b.Id), FirstColor(project, other.Id)));
        var now = project.Assets.Single(x => x.Id == a.Id);
        Assert.Equal(("hero_1", a.SortIndex, a.FolderPath, true, true), (now.Name, now.SortIndex, now.FolderPath, now.IsMapRepresentative, now.IsLocked));
        Assert.Equal(3, project.Assets.Count);
    }

    [Theory]
    [InlineData(AssetCategory.Sprite4Bpp)]
    [InlineData(AssetCategory.Sprite8Bpp)]
    public void Plan_ChangesNothing(AssetCategory category)
    {
        var project = new ProjectState();
        var a = Sprite(project, "hero_1", category, 1);
        var b = Sprite(project, "hero_2", category, 2);

        Assert.True(SpriteBatchReplacer.Plan(project, [Picture(a, Row((100, 1)), 0)], 15).Success);

        Assert.Equal([a, b], project.Assets);
        Assert.Equal((1, 2), (FirstColor(project, a.Id), FirstColor(project, b.Id)));
    }

    [Fact]
    public void FullBank_OldColoursAreFreedFirst_AndFailureChangesNothing()
    {
        var project = new ProjectState();
        var sprites = Enumerable.Range(0, 16).Select(i => Sprite(project, $"s{i}", AssetCategory.Sprite4Bpp, 1 + i * 15, 15)).ToList();

        // Every palette is full: a whole new set fits only in the place of the old one.
        var sheet = Row(Enumerable.Range(0, 16).Select(i => (250 + i * 15, 15)).ToArray());
        Assert.True(SpriteBatchReplacer.Apply(project, sprites.Select((s, i) => Picture(s, sheet, i)).ToList(), 15).Success);
        Assert.Equal(250, FirstColor(project, sprites[0].Id));

        var extra = SpriteBatchReplacer.Apply(project, [Picture(project.Assets[0], Row((1, 40)), 0)], 15);
        Assert.True(extra.Success, extra.Error);
        Assert.Equal(1, extra.ReducedSprites);

        // Eight sprites share one palette; new pictures with 15 colours each need eight palettes, one is free.
        var full = new ProjectState();
        for (var i = 0; i < 15; i++) Sprite(full, $"f{i}", AssetCategory.Sprite4Bpp, 1 + i * 15, 15);
        var small = Enumerable.Range(0, 8).Select(i => Sprite(full, $"h{i}", AssetCategory.Sprite4Bpp, 300 + i)).ToList();
        var before = full.Assets.ToList();
        var big = Row(Enumerable.Range(0, 8).Select(i => (320 + i * 15, 15)).ToArray());

        var failed = SpriteBatchReplacer.Apply(full, small.Select((s, i) => Picture(s, big, i)).ToList(), 15);

        Assert.False(failed.Success);
        Assert.Equal(before, full.Assets);
        Assert.Equal(16, full.Sprite4BppBank.Slots.Count);
        for (var i = 0; i < 8; i++) Assert.Equal(300 + i, FirstColor(full, small[i].Id));
    }

    [Fact]
    public void Snapshot_PutsTileReferencesBack()
    {
        var project = new ProjectState { MetatileGridSize = 2 };
        var blank = ReservedBlankAssetService.EnsureBlankTile(project, AssetCategory.Tile4Bpp);
        var metatile = ReservedBlankAssetService.EnsureBlankMetatile(project, MetatileKind.FourBpp, 2);
        var snapshot = CategorySnapshot.Take(project, AssetCategory.Tile4Bpp);

        project.Assets.Remove(blank);
        project.Tile4BppBank.Clear();
        project.RemapAssetReferences(blank.Id, ReservedBlankAssetService.EnsureBlankTile(project, AssetCategory.Tile4Bpp).Id);
        snapshot.Restore();

        Assert.Equal([blank], project.Assets);
        Assert.All(metatile.Cells, c => Assert.Equal(blank.Id, c.TileAssetId));
        Assert.Single(project.Tile4BppBank.Slots);
    }
}
