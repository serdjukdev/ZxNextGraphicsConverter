using ZxNext.Core.Editing;
using ZxNext.Core.Model;
using ZxNext.Core.Project;

namespace ZxNext.Core.Conversion;

/// <summary>Remembers on every map where a metatile stood and how it looked, just before it is deleted.</summary>
public static class RemovedMetatileRecorder
{
    /// <summary>In: a metatile still in the project, its tiles too. Adds to <see cref="MapAsset.RemovedMetatiles"/>; older records lose the cells taken over.</summary>
    public static void Record(ProjectState project, Metatile metatile)
    {
        if (metatile.IsReservedBlank) return;
        var pictures = new Dictionary<byte, ushort[]>();

        foreach (var map in project.Maps.Where(m => m.MetatileGridSize == metatile.GridSize))
        {
            var layer = metatile.Kind == MetatileKind.FourBpp ? map.TilemapLayer : map.TileLayer8Bpp;
            var perCellAttributes = metatile is { Kind: MetatileKind.FourBpp, GridSize: 1 };
            var cells = Enumerable.Range(0, layer.MetatileIndices.Length)
                .Where(i => layer.MetatileIndices[i] == (byte)metatile.SortIndex)
                .ToList();
            if (cells.Count == 0) continue;

            var taken = cells.ToHashSet();
            var records = new List<RemovedMetatile>();
            foreach (var old in map.RemovedMetatiles)
            {
                if (old.Kind != metatile.Kind || !old.Cells.Any(taken.Contains))
                {
                    records.Add(old);
                    continue;
                }
                var left = old.Cells.Where(c => !taken.Contains(c)).ToArray();
                if (left.Length > 0) records.Add(old.WithCells(left));
            }

            foreach (var group in cells.GroupBy(i => perCellAttributes ? layer.CellAttributes[i] : (byte)0))
            {
                if (!pictures.TryGetValue(group.Key, out var pixels))
                {
                    pixels = Draw(project, metatile, perCellAttributes ? group.Key : null);
                    pictures[group.Key] = pixels;
                }
                if (pixels.All(p => p == RemovedMetatile.Transparent)) continue; // nothing to show

                records.Add(new RemovedMetatile
                {
                    MetatileId = metatile.Id,
                    Name = metatile.Name,
                    Kind = metatile.Kind,
                    PixelSize = map.CellPixelSize,
                    Pixels = pixels,
                    Cells = group.ToArray()
                });
            }
            map.RemovedMetatiles = records;
        }
    }

    /// <summary>The metatile's final colours. <paramref name="cellAttribute"/>: the map cell's own mirror/rotate/palette byte (1x1 Tilemap), else null.</summary>
    private static ushort[] Draw(ProjectState project, Metatile metatile, byte? cellAttribute)
    {
        const int tileSize = 8;
        var size = metatile.GridSize * tileSize;
        var pixels = new ushort[size * size];
        Array.Fill(pixels, RemovedMetatile.Transparent);

        for (var i = 0; i < metatile.Cells.Count; i++)
        {
            var cell = metatile.Cells[i];
            if (project.Assets.FirstOrDefault(a => a.Id == cell.TileAssetId) is not { } tile) continue;
            if (tile.PackedPixelData.Length < tileSize * tileSize / (tile.Category.Is4BitPerPixel() ? 2 : 1)) continue; // damaged tile: must not stop the delete
            var (mirrorX, mirrorY, rotate, slot) = cellAttribute is { } packed
                ? CellAttributePacking.Unpack(packed)
                : (cell.MirrorX, cell.MirrorY, cell.Rotate, cell.PaletteSlotOverride);

            NextPalette palette;
            int transparentIndex;
            if (tile.Category.UsesPaletteBank())
            {
                var bank = project.BankFor(tile.Category);
                palette = bank.Slots[slot is { } s && s >= 0 && s < bank.Slots.Count ? s : tile.PaletteSlotIndex];
                transparentIndex = bank.TransparentIndex;
            }
            else
            {
                palette = project.GetOrCreateFolderPalette(tile.Category, tile.FolderPath);
                transparentIndex = palette.TransparentIndex;
            }

            for (var y = 0; y < tileSize; y++)
            {
                for (var x = 0; x < tileSize; x++)
                {
                    // Same order as the hardware: rotate flips the meaning of mirror X.
                    var fromX = mirrorX ^ rotate ? tileSize - 1 - x : x;
                    var fromY = mirrorY ? tileSize - 1 - y : y;
                    if (rotate) (fromX, fromY) = (fromY, fromX);

                    var index = AssetPixelEditor.GetPixelIndex(tile, fromX, fromY);
                    if (index == transparentIndex || index >= palette.Slots.Count || palette.Slots[index] is not { } color) continue;
                    pixels[(i / metatile.GridSize * tileSize + y) * size + i % metatile.GridSize * tileSize + x] = (ushort)color.ToNineBitValue();
                }
            }
        }
        return pixels;
    }
}
