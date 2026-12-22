using System.Runtime.InteropServices;
using ZxNext.Core.AtlasSlicer;
using ZxNext.Core.Model;
using ZxNext.Core.Project;

namespace ZxNext.Core.Conversion;

/// <summary>
/// Tiles and metatiles a slice can reuse instead of importing a copy, by final colours.
/// Keys: tiles as <see cref="Quantization.CellSignature"/>, metatiles as <see cref="AtlasSliceCache.MetatileKey"/>.
/// </summary>
public sealed record ExistingTileIndex(IReadOnlyDictionary<string, Guid> Tiles, IReadOnlyDictionary<string, Guid> Metatiles)
{
    /// <summary>
    /// In: the folder being sliced into, the metatile size (null = none). Out: its tiles, the blank first,
    /// then the oldest. Empty for anything but tiles, and for an animation sub-folder (it has its own rules).
    /// Animation targets are left out: a new metatile built from them would start moving.
    /// </summary>
    public static ExistingTileIndex Build(ProjectState project, AssetCategory category, string folderPath, int? gridSize)
    {
        var tiles = new Dictionary<string, Guid>();
        var metatiles = new Dictionary<string, Guid>();
        if (!TileDeduplicator.IsTileCategory(category) || category.IsRawTileBankFolder(folderPath)) return new ExistingTileIndex(tiles, metatiles);

        var kind = category == AssetCategory.Tile4Bpp ? MetatileKind.FourBpp : MetatileKind.EightBpp;
        var kindMetatiles = project.Metatiles.Where(m => m.Kind == kind).ToList();
        var animationTargets = project.TileAnimations.SelectMany(a => a.TargetTileIds).ToHashSet();
        var candidates = project.Assets
            .Where(a => a.Category == category && a.FolderPath == folderPath && !animationTargets.Contains(a.Id))
            .OrderByDescending(a => a.IsReservedBlank)
            .ThenBy(a => a.SortIndex)
            .ToList();

        // 1x1 project: a tile whose metatile was deleted cannot be painted, so it must not stand in for a new one.
        if (project.MetatileGridSize == 1)
        {
            var paintable = kindMetatiles.SelectMany(m => m.Cells).Select(c => c.TileAssetId).ToHashSet();
            candidates.RemoveAll(a => !a.IsReservedBlank && !paintable.Contains(a.Id));
        }

        var cellKeys = new Dictionary<Guid, string?>();
        var slots = new Dictionary<Guid, int>();
        foreach (var tile in candidates)
        {
            var signature = TileDeduplicator.SignatureOf(project, tile);
            var key = Convert.ToBase64String(MemoryMarshal.AsBytes(signature.AsSpan()));
            tiles.TryAdd(key, tile.Id);
            cellKeys[tile.Id] = signature.All(c => c == 0xFFFF) ? null : key;
            slots[tile.Id] = tile.PaletteSlotIndex;
        }

        foreach (var metatile in kindMetatiles.Where(m => m.GridSize == gridSize).OrderBy(m => m.SortIndex))
        {
            // Only one that shows its tiles as they are has the same colours as its tiles.
            var plain = metatile.Cells.All(c => cellKeys.ContainsKey(c.TileAssetId) && !c.MirrorX && !c.MirrorY && !c.Rotate
                && (c.PaletteSlotOverride is null || c.PaletteSlotOverride == slots[c.TileAssetId]));
            if (plain) metatiles.TryAdd(AtlasSliceCache.MetatileKey(metatile.Cells.Select(c => cellKeys[c.TileAssetId])), metatile.Id);
        }

        return new ExistingTileIndex(tiles, metatiles);
    }
}
