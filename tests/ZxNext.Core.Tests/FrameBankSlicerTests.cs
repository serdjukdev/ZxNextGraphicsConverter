using ZxNext.Core.AtlasSlicer;
using ZxNext.Core.Conversion;
using ZxNext.Core.Export;
using ZxNext.Core.Model;
using ZxNext.Core.PaletteAllocation;
using ZxNext.Core.Project;
using ZxNext.Core.Quantization;
using Xunit;

namespace ZxNext.Core.Tests;

public class FrameBankSlicerTests
{
    private const string Folder = "tile/4bpp/images/fire";

    /// <summary>One char per 8x8 tile: '.' transparent, a letter A-H = its own solid colour.</summary>
    private static (byte[] Rgba, int Width, int Height) Atlas(params string[] rows)
    {
        int width = rows[0].Length * 8, height = rows.Length * 8;
        var rgba = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var c = rows[y / 8][x / 8];
                if (c == '.') continue;
                var o = (y * width + x) * 4;
                rgba[o] = (byte)((c - 'A') * 36);
                rgba[o + 3] = 255;
            }
        }
        return (rgba, width, height);
    }

    private static SourceImage Source(string name, int width, int height) => new() { FileName = name, FilePath = "", Width = width, Height = height };

    private static FrameBankSliceResult Slice(ProjectState project, bool skip, int columns, int rows, bool[]? included, params string[] atlas)
    {
        var (rgba, width, height) = Atlas(atlas);
        var frames = new AtlasSliceParameters { CellWidth = columns * 8, CellHeight = rows * 8 }.ComputeCellRects(width, height);
        return FrameBankSlicer.Slice(project, Source("fire", width, height), rgba, width, height, Folder, frames, columns, rows, skip, included, default);
    }

    private static GraphicsAsset ImportRootTile(ProjectState project)
    {
        var result = AssetImporter.Import(project, Source("a", 8, 8), Atlas("A").Rgba, AssetCategory.Tile4Bpp, "tile/4bpp/images", DitherMode.None);
        Assert.True(result.Success, result.Error);
        return result.Asset!;
    }

    private static int[] TableIndices(ProjectState project)
    {
        var tiles = TileFrameTableService.FolderTiles(project, Folder).Select(t => t.Id).ToList();
        return TileFrameTableService.For(project, Folder)!.TileIds.Select(id => tiles.IndexOf(id)).ToArray();
    }

    [Fact]
    public void SideBySideFrames_AreStoredFrameByFrame_DuplicatesAndTransparentKept()
    {
        var project = new ProjectState();

        var result = Slice(project, false, 2, 2, null, "ABA.", "CDEF");

        Assert.Equal(2, result.Frames);
        Assert.Equal(["fire_0_0", "fire_8_0", "fire_0_8", "fire_8_8", "fire_16_0", "fire_24_0", "fire_16_8", "fire_24_8"],
            TileFrameTableService.FolderTiles(project, Folder).Select(t => t.Name));
        Assert.Null(TileFrameTableService.For(project, Folder));
    }

    [Fact]
    public void SkipDuplicates_WritesTable_AndLaterSliceReusesTilesOfTheFolder()
    {
        var project = new ProjectState();
        Slice(project, true, 2, 2, null, "ABAB", "CDE.");
        Assert.Equal([0, 1, 2, 3, 0, 1, 4, 5], TableIndices(project));

        var second = Slice(project, true, 2, 2, null, "A.", "FD");

        Assert.Single(second.Imported);
        Assert.Equal([0, 1, 2, 3, 0, 1, 4, 5, 0, 5, 6, 3], TableIndices(project));
        var asm = TileFrameTableExporter.Generate(project, Folder);
        Assert.Contains("tm_frames_fire_count: equ 3", asm);
        Assert.Contains("    db 0,1,4,5   ; frame 1\n", asm);
    }

    [Fact]
    public void SkipDuplicates_IgnoresTheRoot()
    {
        var project = new ProjectState();
        ImportRootTile(project);

        Assert.Single(Slice(project, true, 1, 1, null, "AA").Imported);
    }

    [Fact]
    public void MoreThan256Tiles_AllImported_NoMetatiles_TableUsesWords()
    {
        var project = new ProjectState { MetatileGridSize = 1 };
        Slice(project, false, 1, 1, null, new string('A', 300));
        Slice(project, true, 1, 1, null, "B");

        Assert.Equal(301, TileFrameTableService.FolderTiles(project, Folder).Count);
        Assert.DoesNotContain(project.Metatiles, m => !m.IsReservedBlank);
        Assert.Contains("    dw 300 ", TileFrameTableExporter.Generate(project, Folder));
    }

    [Fact]
    public void ExcludedFrame_IsLeftOut_AndDeletingATileDropsItsFrames()
    {
        var project = new ProjectState();
        var result = Slice(project, true, 1, 1, [true, false, true], "ABC");
        Assert.Equal(1, result.ExcludedFrames);
        Assert.Equal([0, 1], TableIndices(project));

        project.RemoveAsset(result.Imported[0].Id);

        Assert.Equal([0], TableIndices(project));
    }

    [Fact]
    public void AppendingAnotherFrameSize_Throws()
    {
        var project = new ProjectState();
        Slice(project, true, 2, 1, null, "AB");
        Assert.Throws<ArgumentException>(() => TileFrameTableService.Append(project, Folder, 1, 1, [Guid.NewGuid()]));
    }

    /// <summary>Colours of every tile, to prove that moving between palettes changes nothing on screen.</summary>
    private static Dictionary<string, string> Look(ProjectState project) =>
        project.Assets.ToDictionary(a => a.Name, a => TileDeduplicator.SignatureOf(project, a));

    /// <summary>A target tile in a full palette 0, shared with a filler tile.</summary>
    private static (ProjectState Project, GraphicsAsset Target) FullPaletteProject()
    {
        var project = new ProjectState();
        var target = ImportRootTile(project);
        var rgba = new byte[8 * 8 * 4];
        for (var i = 0; i < 64; i++)
        {
            rgba[i * 4 + 1] = (byte)((i % 7 + 1) * 36);
            rgba[i * 4 + 2] = (byte)(i < 32 ? 0 : 255);
            rgba[i * 4 + 3] = 255;
        }
        Assert.True(AssetImporter.Import(project, Source("filler", 8, 8), rgba, AssetCategory.Tile4Bpp, "tile/4bpp/images", DitherMode.None).Success);
        Assert.Equal(0, project.Tile4BppBank.Slots[0].FreeSlotCount);
        TileAnimationService.SetTargetFromTile(project, Folder, target);
        return (project, target);
    }

    [Fact]
    public void FullTargetPalette_WholeFolderAndTargetMoveToOnePalette_NothingLooksDifferent()
    {
        var (project, target) = FullPaletteProject();
        var before = Look(project);

        var result = Slice(project, true, 1, 1, null, "ABCBD");

        Assert.Equal(5, result.Frames);
        Assert.Equal(1, result.MovedTiles);
        Assert.All(TileFrameTableService.FolderTiles(project, Folder), t => Assert.Equal(target.PaletteSlotIndex, t.PaletteSlotIndex));
        Assert.NotEqual(project.Assets.Single(a => a.Name == "filler").PaletteSlotIndex, target.PaletteSlotIndex);
        var after = Look(project);
        Assert.All(before, x => Assert.Equal(x.Value, after[x.Key]));

        var animation = TileAnimationService.For(project, Folder)!;
        Assert.Empty(TileAnimationService.Describe(project, animation).Problems);
        var asm = TileAnimationExporter.Generate(project, animation, 1);
        Assert.Matches(@"(?m)^tm_anim_fire_frames:\s+equ 5\b", asm);
        Assert.DoesNotContain("_frame_size:", asm);
    }

    [Fact]
    public void OptimizingTheBank_KeepsTheFolderAndItsTargetInOnePalette()
    {
        var (project, target) = FullPaletteProject();
        Slice(project, true, 1, 1, null, "ABCD");
        // Colours B-D exist in the root too, so a tile-by-tile repack would be free to split the folder.
        var before = Look(project);

        Assert.True(PaletteBankOptimizer.Optimize(project, AssetCategory.Tile4Bpp).Success);

        Assert.All(TileFrameTableService.FolderTiles(project, Folder), t => Assert.Equal(target.PaletteSlotIndex, t.PaletteSlotIndex));
        Assert.Equal(before, Look(project));
    }

    [Fact]
    public void MoreThan15ColoursInAFolder_ImportsNothing_AndChangesNothing()
    {
        var project = new ProjectState();
        var rgba = new byte[16 * 8 * 4];
        for (var i = 0; i < 128; i++)
        {
            rgba[i * 4] = (byte)(i % 8 * 36);
            rgba[i * 4 + 1] = (byte)(i % 16 < 8 ? 0 : 255);
            rgba[i * 4 + 3] = 255;
        }
        var result = FrameBankSlicer.Slice(project, Source("fire", 16, 8), rgba, 16, 8, Folder,
            [new PixelRect(0, 0, 8, 8), new PixelRect(8, 0, 8, 8)], 1, 1, true, null, default);

        Assert.Equal(2, result.FailedFrames);
        Assert.Contains("16 colours", result.FirstError);
        Assert.Empty(project.Assets);
    }

    [Fact]
    public void FirstTableOfAFolderWithWholeFrames_KeepsThem()
    {
        var (project, _) = FullPaletteProject();
        Slice(project, false, 1, 1, null, "AB");
        Slice(project, true, 1, 1, null, "BC");
        Assert.Equal([0, 1, 1, 2], TableIndices(project));
    }

    [Fact]
    public void TargetOfAnotherSizeThanTheFrames_IsReported_AndStopsTheExport()
    {
        var project = new ProjectState();
        Slice(project, true, 2, 1, null, "ABAC");
        var animation = TileAnimationService.SetTargetFromTile(project, Folder, ImportRootTile(project));

        Assert.Contains(TileAnimationService.Describe(project, animation).Problems, p => p.Contains("same size"));
        Assert.Throws<InvalidOperationException>(() => TileAnimationExporter.Generate(project, animation, 1));
    }

    [Fact]
    public void SaveThenLoad_KeepsTheTable()
    {
        var project = new ProjectState();
        Slice(project, true, 2, 1, null, "ABAC");
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.zxngc");
        try
        {
            ProjectService.Save(project, path);
            var loaded = ProjectService.Load(path);

            Assert.Equal([0, 1, 0, 2], TableIndices(loaded));
            Assert.Equal((2, 1), (loaded.TileFrameTables[0].FrameColumns, loaded.TileFrameTables[0].FrameRows));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
