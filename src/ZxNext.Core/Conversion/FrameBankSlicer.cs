using System.Runtime.InteropServices;
using ZxNext.Core.AtlasSlicer;
using ZxNext.Core.Model;
using ZxNext.Core.PaletteAllocation;
using ZxNext.Core.Project;
using ZxNext.Core.Quantization;

namespace ZxNext.Core.Conversion;

/// <param name="Imported">New tiles, in frame order.</param>
/// <param name="Frames">Frames that made it in.</param>
/// <param name="DuplicatesSkipped">Tiles not added because the folder already has the same one.</param>
/// <param name="ExcludedFrames">Frames switched off by the user.</param>
/// <param name="FailedFrames">Frames dropped whole because one of their tiles failed.</param>
/// <param name="FirstError">Why the first failed frame failed.</param>
/// <param name="MovedTiles">Existing tiles moved to another palette to make room.</param>
public record FrameBankSliceResult(
    IReadOnlyList<GraphicsAsset> Imported, int Frames, int DuplicatesSkipped, int ExcludedFrames, int FailedFrames, string? FirstError, int MovedTiles = 0);

/// <summary>
/// Slices an atlas into a Tile4Bpp sub-folder frame by frame: frames left to right, top to bottom, and
/// the 8x8 tiles inside each frame in the same order. Duplicates are looked for in that folder only.
/// </summary>
public static class FrameBankSlicer
{
    /// <summary>Colour key -> tile id for everything already in the folder. Same key format as <see cref="CellSignature"/>.</summary>
    public static Dictionary<string, Guid> ExistingTiles(ProjectState project, string folderPath)
    {
        var result = new Dictionary<string, Guid>();
        foreach (var tile in TileFrameTableService.FolderTiles(project, folderPath))
        {
            var key = Convert.ToBase64String(MemoryMarshal.AsBytes(TileDeduplicator.SignatureOf(project, tile).AsSpan()));
            result.TryAdd(key, tile.Id);
        }
        return result;
    }

    /// <summary>How many tiles the included frames would add. <paramref name="existing"/>: keys already in the folder.</summary>
    public static int CountNewTiles(
        byte[] rgba, int width, int height, IReadOnlyList<PixelRect> frames, int columns, int rows,
        bool skipDuplicates, IReadOnlyList<bool> included, CellSignatureSettings settings, IEnumerable<string> existing)
    {
        if (!skipDuplicates) return included.Take(frames.Count).Count(i => i) * columns * rows;

        var seen = existing.ToHashSet();
        var count = 0;
        for (var f = 0; f < frames.Count; f++)
        {
            if (f >= included.Count || !included[f]) continue;
            foreach (var rect in AtlasSliceParameters.ComputeSubCellRects(frames[f], columns, rows))
            {
                var cell = PixelRectExtractor.ExtractPadded(rgba, width, height, rect);
                if (seen.Add(CellSignature.Of(cell, rect.Width, rect.Height, settings))) count++;
            }
        }
        return count;
    }

    /// <summary>
    /// Imports the included frames. The frame table is written when duplicates are skipped, and kept up
    /// to date when the folder already has one. <paramref name="progress"/> gets the frame number.
    /// </summary>
    public static FrameBankSliceResult Slice(
        ProjectState project, SourceImage source, byte[] rgba, int width, int height, string folderPath,
        IReadOnlyList<PixelRect> frames, int columns, int rows, bool skipDuplicates, IReadOnlyList<bool>? included,
        CellSignatureSettings settings, Action<int>? progress = null)
    {
        // One palette for the whole folder, chosen once for all the included frames.
        var isIncluded = frames.Select((_, f) => included is null || f >= included.Count || included[f]).ToList();
        var palette = TileBankPalette.Align(project, folderPath, ColorsOf(rgba, width, height, frames.Where((_, f) => isIncluded[f]), columns, rows, settings));
        if (!palette.Success)
        {
            return new FrameBankSliceResult([], 0, 0, isIncluded.Count(i => !i), isIncluded.Count(i => i), palette.Error);
        }

        var known = skipDuplicates ? ExistingTiles(project, folderPath) : [];
        var hasTable = TileFrameTableService.For(project, folderPath) is not null;
        var writeTable = skipDuplicates || hasTable;
        // First table of a folder that already holds whole frames for its target: they go in first.
        var wholeFrames = TileFrameTableService.FolderTiles(project, folderPath).Select(t => t.Id).ToList();
        if (hasTable || TileAnimationService.For(project, folderPath)?.TargetTileIds.Count != columns * rows || wholeFrames.Count % (columns * rows) != 0) wholeFrames.Clear();
        var imported = new List<GraphicsAsset>();
        var tableIds = new List<Guid>();
        int done = 0, duplicates = 0, excluded = 0, failed = 0;
        string? firstError = null;

        for (var f = 0; f < frames.Count; f++)
        {
            progress?.Invoke(f);
            if (!isIncluded[f])
            {
                excluded++;
                continue;
            }

            var frameIds = new List<Guid>();
            var frameNew = new List<(GraphicsAsset Asset, string? Key)>();
            var frameDuplicates = 0;
            string? error = null;

            foreach (var rect in AtlasSliceParameters.ComputeSubCellRects(frames[f], columns, rows))
            {
                var cell = PixelRectExtractor.ExtractPadded(rgba, width, height, rect);
                var key = skipDuplicates ? CellSignature.Of(cell, rect.Width, rect.Height, settings) : null;
                if (key is not null && known.TryGetValue(key, out var knownId))
                {
                    frameIds.Add(knownId);
                    frameDuplicates++;
                    continue;
                }

                var cellSource = new SourceImage
                {
                    Id = source.Id,
                    FileName = $"{source.FileName}_{rect.X}_{rect.Y}",
                    FilePath = source.FilePath,
                    Width = rect.Width,
                    Height = rect.Height
                };
                var result = AssetImporter.Import(project, cellSource, cell, AssetCategory.Tile4Bpp, folderPath, settings.Dither, null, rect.X, rect.Y, stretch: settings.Stretch,
                    bankSlot: palette.Slot >= 0 ? palette.Slot : null);
                if (!result.Success)
                {
                    error = result.Error ?? "import failed";
                    break;
                }

                frameIds.Add(result.Asset!.Id);
                frameNew.Add((result.Asset, key));
                if (key is not null) known[key] = result.Asset.Id;
            }

            if (error is not null)
            {
                // A frame with a hole would shift every tile after it: take the whole frame back out.
                foreach (var (asset, key) in frameNew)
                {
                    project.RemoveAsset(asset.Id);
                    if (key is not null) known.Remove(key);
                }
                failed++;
                firstError ??= error;
                continue;
            }

            done++;
            duplicates += frameDuplicates;
            imported.AddRange(frameNew.Select(n => n.Asset));
            tableIds.AddRange(frameIds);
        }

        if (writeTable && tableIds.Count > 0) TileFrameTableService.Append(project, folderPath, columns, rows, wholeFrames.Concat(tableIds));
        return new FrameBankSliceResult(imported, done, duplicates, excluded, failed, firstError, palette.MovedTiles);
    }

    /// <summary>Every opaque colour of the frames, after the same conversion the import does.</summary>
    private static HashSet<NextColor> ColorsOf(byte[] rgba, int width, int height, IEnumerable<PixelRect> frames, int columns, int rows, CellSignatureSettings settings)
    {
        var colors = new HashSet<NextColor>();
        foreach (var rect in frames.SelectMany(f => AtlasSliceParameters.ComputeSubCellRects(f, columns, rows)))
        {
            var cell = PixelRectExtractor.ExtractPadded(rgba, width, height, rect);
            var matched = NextDitherer.Apply(settings.Stretch.Apply(cell), rect.Width, rect.Height, settings.Dither);
            for (var i = 0; i < matched.Length; i++)
            {
                if (cell[i * 4 + 3] >= 128) colors.Add(matched[i]);
            }
        }
        return colors;
    }
}
