using ZxNext.Core.Editing;
using ZxNext.Core.Model;
using ZxNext.Core.Project;

namespace ZxNext.Core.Conversion;

/// <summary>One set of tiles that look exactly alike. <paramref name="Duplicates"/> are removed and every reference to them is moved to <paramref name="Keeper"/>.</summary>
public record TileDuplicateGroup(GraphicsAsset Keeper, IReadOnlyList<GraphicsAsset> Duplicates);

/// <summary>
/// Finds Tile4Bpp/Tile8Bpp tiles that show exactly the same picture and merges them into one.
/// Compared by final colours (palette applied), so two 4bpp tiles in different palette slots still match.
/// Never removes: the reserved blank, locked tiles, animation frames (Tile4Bpp sub-folders),
/// animation targets, a 4bpp tile some metatile cell shows with a palette slot override.
/// </summary>
public static class TileDeduplicator
{
    private const char TransparentKey = '￿';

    public static bool IsTileCategory(AssetCategory category) =>
        category is AssetCategory.Tile4Bpp or AssetCategory.Tile8Bpp;

    /// <summary>
    /// In: tiles to compare (one category). Out: groups of identical tiles.
    /// The category's blank tile always takes part, so a fully transparent tile merges into it.
    /// <paramref name="onlyGroupsWith"/> set: only groups that contain one of these tile ids.
    /// </summary>
    public static List<TileDuplicateGroup> FindGroups(ProjectState project, IEnumerable<GraphicsAsset> scope, IReadOnlySet<Guid>? onlyGroupsWith = null)
    {
        var animationTargets = project.TileAnimations.SelectMany(a => a.TargetTileIds).ToHashSet();
        var overrideReferenced = project.Metatiles
            .SelectMany(m => m.Cells)
            .Where(c => c.PaletteSlotOverride is not null)
            .Select(c => c.TileAssetId)
            .ToHashSet();

        var candidates = scope
            .Where(a => IsTileCategory(a.Category))
            .Where(a => !a.Category.IsRawTileBankFolder(a.FolderPath))
            .Where(a => !animationTargets.Contains(a.Id))
            .ToList();

        foreach (var category in candidates.Select(a => a.Category).Distinct().ToList())
        {
            var blank = project.Assets.FirstOrDefault(a => a.Category == category && a.IsReservedBlank);
            if (blank is not null && !candidates.Contains(blank)) candidates.Add(blank);
        }

        bool CanRemove(GraphicsAsset a) => !a.IsReservedBlank && !a.IsLocked && !overrideReferenced.Contains(a.Id);

        var groups = new List<TileDuplicateGroup>();
        foreach (var same in candidates.GroupBy(a => (a.Category, a.Width, a.Height, Key: SignatureOf(project, a))))
        {
            if (same.Count() < 2) continue;
            if (onlyGroupsWith is not null && !same.Any(a => onlyGroupsWith.Contains(a.Id))) continue;

            // Keeper: the blank, else a tile that must stay anyway, else the oldest.
            var keeper = same
                .OrderByDescending(a => a.IsReservedBlank)
                .ThenBy(a => CanRemove(a))
                .ThenBy(a => a.SortIndex)
                .First();

            var duplicates = same.Where(a => a != keeper && CanRemove(a)).OrderBy(a => a.SortIndex).ToList();
            if (duplicates.Count > 0) groups.Add(new TileDuplicateGroup(keeper, duplicates));
        }

        return groups.OrderBy(g => g.Keeper.SortIndex).ToList();
    }

    /// <summary>
    /// In: groups from <see cref="FindGroups"/>. Moves every reference of each duplicate to its keeper,
    /// removes the duplicates, compacts the palettes they used. Out: removed tiles.
    /// Rewrites pixel indices of other tiles (palette compaction): the caller clears undo.
    /// </summary>
    public static List<GraphicsAsset> Apply(ProjectState project, IReadOnlyList<TileDuplicateGroup> groups)
    {
        var removed = new List<GraphicsAsset>();
        var bankSlots = new HashSet<(AssetCategory Category, int Slot)>();
        var flatFolders = new HashSet<(AssetCategory Category, string FolderPath)>();

        foreach (var group in groups)
        {
            foreach (var duplicate in group.Duplicates)
            {
                project.RemapAssetReferences(duplicate.Id, group.Keeper.Id);
                if (!project.RemoveAsset(duplicate.Id)) continue;
                removed.Add(duplicate);
                if (duplicate.Category.UsesPaletteBank()) bankSlots.Add((duplicate.Category, duplicate.PaletteSlotIndex));
                else flatFolders.Add((duplicate.Category, duplicate.FolderPath));
            }
        }

        // Slots first (by old index), then drop the slots nobody uses any more.
        foreach (var (category, slot) in bankSlots) project.CompactPaletteBankSlot(category, slot);
        foreach (var category in bankSlots.Select(s => s.Category).Distinct()) project.CompactPaletteBank(category);
        foreach (var (category, folderPath) in flatFolders) project.CompactFlatPalette(category, folderPath);

        return removed;
    }

    /// <summary>In: any asset. Out: its picture as RGBA, in the colours of its palette.</summary>
    public static byte[] PixelsOf(ProjectState project, GraphicsAsset asset)
    {
        var signature = SignatureOf(project, asset);
        var rgba = new byte[signature.Length * 4];
        for (var i = 0; i < signature.Length; i++)
        {
            if (signature[i] == TransparentKey) continue;
            var color = new NextColor((byte)(signature[i] >> 6 & 7), (byte)(signature[i] >> 3 & 7), (byte)(signature[i] & 7));
            (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2]) = color.ToDisplayRgb24();
            rgba[i * 4 + 3] = 255;
        }
        return rgba;
    }

    /// <summary>The tile's final colours as a string key: one char per pixel, 9-bit Next colour plus priority bit, transparent = 0xFFFF.</summary>
    public static string SignatureOf(ProjectState project, GraphicsAsset asset)
    {
        NextPalette palette;
        int transparentIndex;
        if (asset.Category.UsesPaletteBank())
        {
            var bank = project.BankFor(asset.Category);
            palette = bank.Slots[asset.PaletteSlotIndex];
            transparentIndex = bank.TransparentIndex;
        }
        else
        {
            palette = project.GetOrCreateFolderPalette(asset.Category, asset.FolderPath);
            transparentIndex = palette.TransparentIndex;
        }

        var chars = new char[asset.Width * asset.Height];
        for (var y = 0; y < asset.Height; y++)
        {
            for (var x = 0; x < asset.Width; x++)
            {
                var index = AssetPixelEditor.GetPixelIndex(asset, x, y);
                chars[y * asset.Width + x] = index == transparentIndex || index >= palette.Slots.Count || palette.Slots[index] is not { } color
                    ? TransparentKey
                    : (char)((color.R3 << 6) | (color.G3 << 3) | color.B3 | (color.Priority ? 0x200 : 0));
            }
        }
        return new string(chars);
    }
}
