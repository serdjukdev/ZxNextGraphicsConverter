using ZxNext.Core.Conversion;
using ZxNext.Core.Editing;
using ZxNext.Core.Model;
using ZxNext.Core.Project;

namespace ZxNext.Core.PaletteAllocation;

/// <param name="Slot">The palette the folder now uses. -1: not decided here, a metatile palette override rules it.</param>
/// <param name="MovedTiles">How many existing tiles changed palette.</param>
public record TileBankPaletteResult(bool Success, int Slot, int MovedTiles, string? Error);

/// <summary>
/// Keeps every Tile4Bpp sub-folder in ONE palette, together with the tiles its animation replaces: a
/// frame change copies pixels only and never touches the palette number in the map. When the current
/// palette has no room, the whole set moves to one that has, or to a new one. Colours never change.
/// </summary>
public static class TileBankPalette
{
    /// <summary>
    /// In: the folder, the colours about to be added, an asset to leave out (it is being replaced).
    /// Out: the palette that now holds all of it, colours included. On failure nothing is changed.
    /// </summary>
    public static TileBankPaletteResult Align(ProjectState project, string folderPath, IReadOnlyCollection<NextColor> newColors, Guid? excludeAssetId = null)
    {
        if (TargetsUseOverride(project, folderPath)) return new TileBankPaletteResult(true, -1, 0, null);

        var bank = project.Tile4BppBank;
        var tiles = BoundTiles(project, folderPath).Where(t => t.Id != excludeAssetId).ToList();
        var pixels = tiles.ToDictionary(t => t.Id, t => PixelColors(bank, t));
        var colors = newColors.Concat(pixels.Values.SelectMany(p => p).OfType<NextColor>()).Distinct().ToList();
        if (colors.Count > PaletteBank.SlotUsableColors)
        {
            return Fail($"'{folderPath}' would need {colors.Count} colours together with the tiles it animates, and one 4bpp palette holds {PaletteBank.SlotUsableColors}. " +
                        "The whole sub-folder shares one palette, because a frame change does not change the palette on the map. Reduce the colours and try again.");
        }

        // The palette the replaced tiles already use comes first, then those of the folder's own tiles.
        var slots = tiles.OrderBy(t => t.FolderPath == folderPath).Select(t => t.PaletteSlotIndex).Distinct().ToList();
        var fitting = slots.Where(s => s < bank.Slots.Count && colors.Count(c => !bank.Slots[s].Contains(c)) <= bank.Slots[s].FreeSlotCount).ToList();
        var current = fitting.Count > 0 ? fitting[0] : -1;

        var moving = tiles.Where(t => t.PaletteSlotIndex != current).ToList();
        if (moving.Count > 0 && FindOverride(project, moving) is { } overrideError) return Fail(overrideError);

        var allocation = current >= 0
            ? PaletteAllocator.AllocateInSlot(bank, colors, current)
            : PaletteAllocator.Allocate(bank, colors);
        if (!allocation.Success)
        {
            return Fail($"No palette has room for the {colors.Count} colours of '{folderPath}' and all {PaletteBank.MaxSlots} palettes are taken. Reduce colours or optimize the palette bank.");
        }

        var slot = allocation.SlotIndex;
        moving = tiles.Where(t => t.PaletteSlotIndex != slot).ToList();
        if (moving.Count == 0) return new TileBankPaletteResult(true, slot, 0, null);

        var oldSlots = moving.Select(t => t.PaletteSlotIndex).Where(s => s < bank.Slots.Count).Distinct().ToList();
        foreach (var tile in moving)
        {
            var tilePixels = pixels[tile.Id];
            for (var i = 0; i < tilePixels.Length; i++)
            {
                AssetPixelEditor.SetPixelIndex(tile, i % tile.Width, i / tile.Width,
                    tilePixels[i] is { } color ? allocation.ColorToIndex[color] : bank.TransparentIndex);
            }
            tile.PaletteSlotIndex = slot;
        }
        project.BankTileMoves++;

        // Free what the tiles left behind. Skipped with overrides around: those cells rely on palette numbers and positions.
        if (!AnyOverride(project))
        {
            foreach (var old in oldSlots) project.CompactPaletteBankSlot(AssetCategory.Tile4Bpp, old);
            project.CompactPaletteBank(AssetCategory.Tile4Bpp);
            slot = moving[0].PaletteSlotIndex;
        }
        return new TileBankPaletteResult(true, slot, moving.Count, null);
    }

    /// <summary>Aligns every sub-folder. Out: errors of those that could not be put into one palette.</summary>
    public static List<string> AlignAll(ProjectState project)
    {
        var errors = new List<string>();
        foreach (var folder in Folders(project))
        {
            if (Align(project, folder, []) is { Success: false, Error: { } error }) errors.Add(error);
        }
        return errors;
    }

    /// <summary>Sets of tiles that must stay in one palette, for a repack of the whole bank.</summary>
    public static List<List<GraphicsAsset>> BoundSets(ProjectState project)
    {
        var sets = new List<List<GraphicsAsset>>();
        var seen = new HashSet<Guid>();
        foreach (var folder in Folders(project))
        {
            if (TargetsUseOverride(project, folder)) continue;
            var tiles = BoundTiles(project, folder);
            if (tiles.Any(t => seen.Contains(t.Id))) continue; // same set, reached from another folder
            foreach (var tile in tiles) seen.Add(tile.Id);
            sets.Add(tiles);
        }
        return sets;
    }

    /// <summary>The folder whose palette this tile must follow: its own sub-folder, or the one whose animation replaces it. Null: free.</summary>
    public static string? FolderRuling(ProjectState project, AssetCategory category, string folderPath, Guid? assetId)
    {
        if (category != AssetCategory.Tile4Bpp) return null;
        if (category.IsRawTileBankFolder(folderPath)) return folderPath;
        return assetId is { } id ? project.TileAnimations.FirstOrDefault(a => a.TargetTileIds.Contains(id))?.FolderPath : null;
    }

    private static List<string> Folders(ProjectState project) =>
        project.Assets
            .Where(a => a.Category.IsRawTileBankFolder(a.FolderPath))
            .Select(a => a.FolderPath)
            .Distinct()
            .ToList();

    /// <summary>The folder's tiles, the tiles it replaces, and every other folder that replaces one of the same tiles.</summary>
    private static List<GraphicsAsset> BoundTiles(ProjectState project, string folderPath)
    {
        var byId = project.Assets.Where(a => a.Category == AssetCategory.Tile4Bpp).ToLookup(a => a.Id);
        var result = new List<GraphicsAsset>();
        var ids = new HashSet<Guid>();
        var folders = new HashSet<string> { folderPath };
        var queue = new Queue<string>(folders);
        while (queue.TryDequeue(out var folder))
        {
            foreach (var tile in TileFrameTableService.FolderTiles(project, folder))
            {
                if (ids.Add(tile.Id)) result.Add(tile);
            }
            foreach (var targetId in TileAnimationService.For(project, folder)?.TargetTileIds ?? [])
            {
                if (byId[targetId].FirstOrDefault() is { } target && ids.Add(targetId)) result.Add(target);
                foreach (var other in project.TileAnimations.Where(a => a.TargetTileIds.Contains(targetId)))
                {
                    if (folders.Add(other.FolderPath)) queue.Enqueue(other.FolderPath);
                }
            }
        }
        return result;
    }

    /// <summary>True when the animated metatile draws a replaced tile with a palette override: that number rules, per position.</summary>
    private static bool TargetsUseOverride(ProjectState project, string folderPath)
    {
        if (TileAnimationService.For(project, folderPath) is not { SourceMetatileId: { } metatileId } animation) return false;
        return project.Metatiles.FirstOrDefault(m => m.Id == metatileId) is { } metatile
               && metatile.Cells.Any(c => c.PaletteSlotOverride is not null && animation.TargetTileIds.Contains(c.TileAssetId));
    }

    /// <summary>Moving a tile that some cell draws with a palette override would change how that cell looks.</summary>
    private static string? FindOverride(ProjectState project, List<GraphicsAsset> moving)
    {
        var ids = moving.Select(t => t.Id).ToHashSet();
        var metatile = project.Metatiles.FirstOrDefault(m => m.Cells.Any(c => c.PaletteSlotOverride is not null && ids.Contains(c.TileAssetId)));
        if (metatile is not null)
        {
            return $"The tiles have to move to another palette, but metatile '{metatile.Name}' draws one of them with a palette override. Remove that override first.";
        }
        return moving.Any(t => !t.Category.IsRawTileBankFolder(t.FolderPath)) && AnyMapOverride(project)
            ? "The tiles have to move to another palette, but a map in this project uses palette overrides on its cells, which would then show wrong colours. Remove those overrides first."
            : null;
    }

    public static bool AnyOverride(ProjectState project) =>
        AnyMapOverride(project) || project.Metatiles.Any(m => m.Kind == MetatileKind.FourBpp && m.Cells.Any(c => c.PaletteSlotOverride is not null));

    private static bool AnyMapOverride(ProjectState project) =>
        project.Maps.Any(m => m.TilemapLayer.CellAttributes.Any(HasOverride))
        || project.Templates.Any(t => t.CellAttributes?.Any(HasOverride) == true)
        || project.AutoTileSets.Any(s => s.Pieces.Values.Any(p => p.Any(x => HasOverride(x.Attribute))));

    private static bool HasOverride(byte packed) => CellAttributePacking.Unpack(packed).PaletteSlotOverride is not null;

    /// <summary>The tile's pixels as colours, null = transparent.</summary>
    private static NextColor?[] PixelColors(PaletteBank bank, GraphicsAsset tile)
    {
        var result = new NextColor?[tile.Width * tile.Height];
        if (tile.PaletteSlotIndex >= bank.Slots.Count) return result;

        var slot = bank.Slots[tile.PaletteSlotIndex];
        for (var i = 0; i < result.Length; i++)
        {
            var index = AssetPixelEditor.GetPixelIndex(tile, i % tile.Width, i / tile.Width);
            result[i] = index == slot.TransparentIndex ? null : slot.Slots[index];
        }
        return result;
    }

    private static TileBankPaletteResult Fail(string error) => new(false, -1, 0, error);
}
