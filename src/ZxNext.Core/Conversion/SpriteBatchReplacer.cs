using ZxNext.Core.AtlasSlicer;
using ZxNext.Core.Model;
using ZxNext.Core.PaletteAllocation;
using ZxNext.Core.Project;
using ZxNext.Core.Quantization;

namespace ZxNext.Core.Conversion;

/// <summary>One pair: the sprite and the place its new picture is cut from (top left corner, source pixels).</summary>
public sealed record SpritePicture(GraphicsAsset Sprite, SourceImage Source, byte[] Rgba32, int Width, int Height, int X, int Y);

/// <param name="Error">Why nothing was changed.</param>
/// <param name="Replaced">The sprites with their new pictures: same id, name and position.</param>
/// <param name="ReducedSprites">Sprites that had more colours than allowed.</param>
/// <param name="PalettesUsed">4bpp palettes taken afterwards, null for 8bpp.</param>
public sealed record SpriteBatchResult(string? Error, IReadOnlyList<GraphicsAsset> Replaced, int ReducedSprites, int? PalettesUsed)
{
    public bool Success => Error is null;
}

/// <summary>
/// Gives many sprites of one category new pictures in one go. Each stays the same asset, so maps, objects
/// and animations do not change. The colours of all old pictures are freed before the new ones go in.
/// </summary>
public static class SpriteBatchReplacer
{
    /// <summary>What <see cref="Apply"/> would do. The project is put back afterwards.</summary>
    public static SpriteBatchResult Plan(ProjectState project, IReadOnlyList<SpritePicture> pictures, int maxColors) => Run(project, pictures, maxColors, keep: false);

    /// <summary>All or nothing: on failure the project stays as it was.</summary>
    public static SpriteBatchResult Apply(ProjectState project, IReadOnlyList<SpritePicture> pictures, int maxColors) => Run(project, pictures, maxColors, keep: true);

    private static SpriteBatchResult Run(ProjectState project, IReadOnlyList<SpritePicture> pictures, int maxColors, bool keep)
    {
        if (pictures.Count == 0) return Fail("No pictures assigned.");
        var category = pictures[0].Sprite.Category;
        if (pictures.Any(p => !p.Sprite.Category.IsSprite() || p.Sprite.Category != category)) return Fail("Only sprites of one category can be replaced together.");

        var snapshot = CategorySnapshot.Take(project, category);
        var done = false;
        try
        {
            var result = Replace(project, pictures, category, maxColors);
            done = result.Success && keep;
            return result;
        }
        finally
        {
            if (!done) snapshot.Restore();
        }
    }

    private static SpriteBatchResult Replace(ProjectState project, IReadOnlyList<SpritePicture> pictures, AssetCategory category, int maxColors)
    {
        foreach (var picture in pictures) project.RemoveAsset(picture.Sprite.Id);
        if (category.UsesPaletteBank())
        {
            foreach (var slot in pictures.Select(p => p.Sprite.PaletteSlotIndex).Distinct().ToList()) project.CompactPaletteBankSlot(category, slot);
            project.CompactPaletteBank(category);
        }
        else
        {
            foreach (var folder in pictures.Select(p => p.Sprite.FolderPath).Distinct()) project.CompactFlatPalette(category, folder);
        }

        var stretches = new Dictionary<(Guid, StretchMode), LevelStretch>();
        var replaced = new List<GraphicsAsset>();
        var reduced = 0;
        foreach (var picture in pictures)
        {
            var sprite = picture.Sprite;
            if (!stretches.TryGetValue((picture.Source.Id, sprite.StretchMode), out var stretch))
            {
                stretches[(picture.Source.Id, sprite.StretchMode)] = stretch = LevelStretch.Measure(picture.Rgba32, sprite.StretchMode);
            }
            var rgba = PixelRectExtractor.ExtractPadded(picture.Rgba32, picture.Width, picture.Height, new PixelRect(picture.X, picture.Y, sprite.Width, sprite.Height));
            var colors = NextDitherer.Apply(stretch.Apply(rgba), sprite.Width, sprite.Height, sprite.DitherMode);
            if (colors.Where((_, i) => rgba[i * 4 + 3] >= 128).Distinct().Count() > maxColors) reduced++;

            var source = new SourceImage { Id = picture.Source.Id, FileName = sprite.Name, FilePath = picture.Source.FilePath, Width = sprite.Width, Height = sprite.Height };
            ImportResult Import() => AssetImporter.Import(project, source, rgba, category, sprite.FolderPath, sprite.DitherMode, maxColors,
                picture.X, picture.Y, replacingAssetId: sprite.Id, stretch: stretch);

            var result = Import();
            if (result.Reason == ImportFailureReason.PaletteOverflow && PaletteBankOptimizer.Optimize(project, category).Success) result = Import();
            if (!result.Success)
            {
                return Fail(result.Reason is ImportFailureReason.PaletteOverflow or ImportFailureReason.FlatPaletteFull
                    ? $"No palette has room for the colours of '{sprite.Name}'. Lower the colours per sprite, or replace fewer sprites."
                    : $"'{sprite.Name}': {result.Error}");
            }

            result.Asset!.Name = sprite.Name;
            result.Asset.SortIndex = sprite.SortIndex;
            result.Asset.IsLocked = sprite.IsLocked;
            result.Asset.IsMapRepresentative = sprite.IsMapRepresentative;
            replaced.Add(result.Asset);
        }

        return new SpriteBatchResult(null, replaced, reduced, category.UsesPaletteBank() ? project.BankFor(category).Slots.Count : null);
    }

    private static SpriteBatchResult Fail(string error) => new(error, [], 0, null);
}
