using ZxNext.Core.Model;
using ZxNext.Core.Project;

namespace ZxNext.Core.Conversion;

/// <summary>Copies a metatile next to itself, and rotates or mirrors one in place.</summary>
public static class MetatileTurnService
{
    /// <summary>In: a metatile. Out: its copy, placed right after it. Maps and templates follow the moved indices. Fails when the kind is full.</summary>
    public static MetatileCreateResult CopyNextTo(ProjectState project, Metatile metatile)
    {
        var cells = metatile.Cells.Select(c => new MetatileCell
        {
            TileAssetId = c.TileAssetId,
            MirrorX = c.MirrorX,
            MirrorY = c.MirrorY,
            Rotate = c.Rotate,
            PaletteSlotOverride = c.PaletteSlotOverride
        }).ToList();
        var result = MetatileService.Create(project, metatile.Name, metatile.Kind, metatile.GridSize, cells);
        if (result.Metatile is not { } copy) return result;

        var order = project.Metatiles.Where(m => m.Kind == metatile.Kind && m.GridSize == metatile.GridSize && m != copy)
            .OrderBy(m => m.SortIndex).ToList();
        order.Insert(order.IndexOf(metatile) + 1, copy);
        MetatileReorderService.Reorder(project, order);
        return result;
    }

    /// <summary>
    /// Turns the whole picture; id, name and index stay. 4bpp turns cells with their hardware bits. 8bpp has no such
    /// bits, so a cell takes a tile that already has the turned pixels, or a new one. Out: the new tiles.
    /// </summary>
    public static List<GraphicsAsset> Turn(ProjectState project, Metatile metatile, PictureTurn turn)
    {
        var created = new List<GraphicsAsset>();
        var size = metatile.GridSize;
        var cells = new List<MetatileCell>();
        for (var i = 0; i < size * size; i++)
        {
            var (x, y) = TileTurn.SourceOf(turn, i % size, i / size, size);
            var old = metatile.Cells[y * size + x];
            var cell = new MetatileCell { TileAssetId = old.TileAssetId, PaletteSlotOverride = old.PaletteSlotOverride };
            if (metatile.Kind == MetatileKind.FourBpp)
            {
                var bits = TileTurn.Then(TileTurn.Of(old.MirrorX, old.MirrorY, old.Rotate), turn);
                (cell.MirrorX, cell.MirrorY, cell.Rotate) = ((bits & 1) != 0, (bits & 2) != 0, (bits & 4) != 0);
            }
            else if (project.Assets.FirstOrDefault(a => a.Id == old.TileAssetId) is { IsReservedBlank: false } tile)
            {
                cell.TileAssetId = TurnedTile(project, tile, turn, created).Id;
            }
            cells.Add(cell);
        }
        metatile.Cells = cells;
        return created;
    }

    /// <summary>In: an 8bpp tile. Out: a tile of its folder with the turned pixels, itself if it looks the same; a new one is added to the project and to <paramref name="created"/>.</summary>
    private static GraphicsAsset TurnedTile(ProjectState project, GraphicsAsset tile, PictureTurn turn, List<GraphicsAsset> created)
    {
        var pixels = TileTurn.Apply(tile.PackedPixelData, 1, TileTurn.Then(0, turn));
        if (pixels.AsSpan().SequenceEqual(tile.PackedPixelData)) return tile;

        // One palette for the category, so equal bytes are equal pictures.
        var existing = project.Assets
            .Where(a => a.Category == tile.Category && a.FolderPath == tile.FolderPath && a.IsPriority == tile.IsPriority && a.PackedPixelData.AsSpan().SequenceEqual(pixels))
            .MinBy(a => a.SortIndex);
        if (existing is not null) return existing;

        var turned = new GraphicsAsset
        {
            Name = AssetImporter.EnsureUniqueName(project, tile.Name, null),
            Category = tile.Category,
            Width = tile.Width,
            Height = tile.Height,
            PackedPixelData = pixels,
            FolderPath = tile.FolderPath,
            SortIndex = AssetImporter.NextSortIndex(project),
            PaletteSlotIndex = tile.PaletteSlotIndex,
            DitherMode = tile.DitherMode,
            StretchMode = tile.StretchMode,
            SourceImageId = tile.SourceImageId,
            SourceOffsetX = tile.SourceOffsetX,
            SourceOffsetY = tile.SourceOffsetY,
            SourceCropWidth = tile.SourceCropWidth,
            SourceCropHeight = tile.SourceCropHeight,
            SourceTurn = TileTurn.Then(tile.SourceTurn, turn),
            IsPriority = tile.IsPriority
        };
        project.Assets.Add(turned);
        created.Add(turned);
        return turned;
    }
}
