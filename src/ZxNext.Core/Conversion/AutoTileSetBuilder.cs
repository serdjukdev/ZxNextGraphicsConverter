using ZxNext.Core.Model;
using ZxNext.Core.PaletteAllocation;
using ZxNext.Core.Project;

namespace ZxNext.Core.Conversion;

/// <summary>A picture that is to become a metatile: where it is cut from (top left corner, source pixels).</summary>
public sealed record SetPicture(SourceImage Source, byte[] Rgba32, int Width, int Height, int X, int Y);

/// <param name="Error">Why nothing was changed.</param>
/// <param name="Set">The set with real metatiles in place of the pictures.</param>
/// <param name="ReusedMetatiles">Pictures the project already had a metatile for.</param>
/// <param name="FreeTileSlots">Afterwards; null = no limit (8bpp).</param>
public sealed record SetBuildResult(string? Error, AutoTileSet? Set, int NewMetatiles, int ReusedMetatiles, IReadOnlyList<GraphicsAsset> NewTiles, int? FreeTileSlots, int FreeMetatileSlots);

/// <param name="Cells">Map cells redrawn with the set.</param>
/// <param name="KeptMetatiles">Old metatiles that stay, because a template or an animation uses them.</param>
public sealed record SetReplaceResult(int Cells, int Maps, int RemovedMetatiles, int KeptMetatiles, IReadOnlyList<Guid> RemovedTiles);

/// <summary>Makes metatiles from the pictures of a set, and puts a set in place of older metatiles on the maps.</summary>
public static class AutoTileSetBuilder
{
    /// <summary>What <see cref="Apply"/> would do. Runs on a copy, the project is not changed.</summary>
    public static SetBuildResult Plan(ProjectState project, AutoTileSet draft, IReadOnlyDictionary<Guid, SetPicture> pictures, MetatileBatchSettings settings)
    {
        ReservedBlankAssetService.EnsureBlankMetatile(project, draft.Kind, draft.GridSize); // on the copy it could renumber the shared maps
        var copy = MetatileBatchReplacer.CopyTiles(project);
        copy.AutoTileSets.AddRange(project.AutoTileSets);
        return Run(copy, draft, pictures, settings);
    }

    /// <summary>
    /// In: a set where some pieces name a picture (a key of <paramref name="pictures"/>) instead of a metatile.
    /// Adds the metatiles and tiles, all or nothing. Equal tiles are shared, also turned and mirrored ones
    /// (4bpp), and what the project already has is reused. Storing the set is left to the caller.
    /// </summary>
    public static SetBuildResult Apply(ProjectState project, AutoTileSet draft, IReadOnlyDictionary<Guid, SetPicture> pictures, MetatileBatchSettings settings)
    {
        var plan = Plan(project, draft, pictures, settings);
        return plan.Error is null ? Run(project, draft, pictures, settings) : plan;
    }

    private static SetBuildResult Run(ProjectState project, AutoTileSet draft, IReadOnlyDictionary<Guid, SetPicture> pictures, MetatileBatchSettings settings)
    {
        var set = draft.Copy();
        var blankTile = ReservedBlankAssetService.EnsureBlankTile(project, set.Kind == MetatileKind.FourBpp ? AssetCategory.Tile4Bpp : AssetCategory.Tile8Bpp);
        var made = new Dictionary<Guid, Metatile>();
        foreach (var (mask, pieces) in set.Pieces)
        {
            foreach (var piece in pieces.Where(p => pictures.ContainsKey(p.MetatileId) && !made.ContainsKey(p.MetatileId)))
            {
                var cells = Enumerable.Range(0, set.GridSize * set.GridSize).Select(_ => new MetatileCell { TileAssetId = blankTile.Id }).ToList();
                var result = MetatileService.Create(project, $"{set.Name}_{NameOf(mask)}", set.Kind, set.GridSize, cells);
                if (result.Metatile is not { } metatile) return new SetBuildResult(result.Error, null, 0, 0, [], null, 0);
                made[piece.MetatileId] = metatile;
            }
        }

        IReadOnlyList<GraphicsAsset> newTiles = [];
        var reused = 0;
        if (made.Count > 0)
        {
            var batch = made.Select(m => (Picture: pictures[m.Key], Metatile: m.Value))
                .Select(m => new MetatilePicture(m.Metatile, m.Picture.Source, m.Picture.Rgba32, m.Picture.Width, m.Picture.Height, m.Picture.X, m.Picture.Y)).ToList();
            var result = MetatileBatchReplacer.Run(project, batch, settings with { AllowFlips = true });
            if (result.Error is { } error) return new SetBuildResult(error, null, 0, 0, [], null, 0);
            newTiles = result.Created;
            var doubles = new List<GraphicsAsset>();

            // A picture that came out just like a metatile already there: use that one.
            var inOtherSets = project.AutoTileSets.Where(s => s.Id != set.Id).SelectMany(s => s.Pieces.Values.SelectMany(p => p)).Select(p => p.MetatileId).ToHashSet();
            var madeIds = made.Values.Select(m => m.Id).ToHashSet();
            var byLook = new Dictionary<string, Metatile>();
            foreach (var metatile in project.Metatiles.Where(m => m.Kind == set.Kind && m.GridSize == set.GridSize && !m.IsReservedBlank && !madeIds.Contains(m.Id) && !inOtherSets.Contains(m.Id)))
            {
                byLook.TryAdd(LookOf(project, metatile), metatile);
            }
            foreach (var (id, metatile) in made.ToList())
            {
                if (byLook.TryAdd(LookOf(project, metatile), metatile)) continue;
                made[id] = byLook[LookOf(project, metatile)];
                MetatileService.Delete(project, metatile);
                reused++;
                // 1x1 project: the metatile had a tile of its own, which goes with it.
                if (set.GridSize == 1 && newTiles.FirstOrDefault(t => t.Id == metatile.Cells[0].TileAssetId) is { } own) doubles.Add(own);
            }
            if (doubles.Count > 0)
            {
                MetatileBatchReplacer.RemoveTiles(project, doubles[0].Category, doubles);
                newTiles = newTiles.Except(doubles).ToList();
            }
        }

        foreach (var mask in set.Pieces.Keys.ToList())
        {
            // Repeats are the chance of a picture and stay. Different pictures that became one metatile do not add up.
            set.Pieces[mask] = set.Pieces[mask].GroupBy(p => p)
                .Select(g => (Piece: made.TryGetValue(g.Key.MetatileId, out var m) ? g.Key with { MetatileId = m.Id } : g.Key, Count: g.Count()))
                .GroupBy(x => x.Piece)
                .SelectMany(g => Enumerable.Repeat(g.Key, g.Max(x => x.Count))).ToList();
        }
        var category = blankTile.Category;
        return new SetBuildResult(null, set, made.Count - reused, reused, newTiles,
            category == AssetCategory.Tile4Bpp
                ? Math.Max(0, Export.AssetExportIndexer.MaxAssetsPerCategory - project.Assets.Count(a => a.Category == category && a.FolderPath == category.ToFolderPath()))
                : null,
            MetatileService.MaxPerKind - project.Metatiles.Count(m => m.Kind == set.Kind));
    }

    /// <summary>
    /// Redraws every map cell that holds one of the old metatiles with the set, then deletes the old metatiles
    /// nothing uses any more and the tiles only they showed. Metatile indices move: the caller clears undo.
    /// </summary>
    public static SetReplaceResult ReplaceOnMaps(ProjectState project, AutoTileSet set, IReadOnlySet<Guid> oldMetatiles, Random random)
    {
        var own = set.Pieces.Values.SelectMany(p => p).Select(p => p.MetatileId).ToHashSet();
        var old = project.Metatiles.Where(m => oldMetatiles.Contains(m.Id) && !own.Contains(m.Id) && !m.IsReservedBlank && m.Kind == set.Kind && m.GridSize == set.GridSize).ToList();
        if (own.Count == 0 || old.Count == 0) return new SetReplaceResult(0, 0, 0, 0, []);

        var oldValues = old.Select(m => (byte)m.SortIndex).ToHashSet();
        int cellCount = 0, mapCount = 0;
        foreach (var map in project.Maps.Where(m => m.MetatileGridSize == set.GridSize))
        {
            var layer = set.Kind == MetatileKind.FourBpp ? map.TilemapLayer : map.TileLayer8Bpp;
            var cells = Enumerable.Range(0, layer.MetatileIndices.Length).Where(i => oldValues.Contains(layer.MetatileIndices[i])).ToList();
            if (cells.Count == 0) continue;
            foreach (var write in AutoTiler.Plan(project, map, set.Kind, cells, set, random))
            {
                layer.MetatileIndices[write.Cell] = write.Value;
                if (layer.CellAttributes.Length > 0) layer.CellAttributes[write.Cell] = write.Attribute;
            }
            cellCount += cells.Count;
            mapCount++;
        }

        var inTemplates = project.Templates.Where(t => t.Kind == set.Kind).SelectMany(t => t.MetatileIndices).ToHashSet();
        var inAnimations = project.TileAnimations.Select(a => a.SourceMetatileId).ToHashSet();
        var unused = old.Where(m => !inTemplates.Contains((byte)m.SortIndex) && !inAnimations.Contains(m.Id)).ToList();
        var tileIds = unused.SelectMany(m => m.Cells).Select(c => c.TileAssetId).ToHashSet();
        foreach (var metatile in unused) MetatileService.Delete(project, metatile);

        tileIds.ExceptWith(project.Metatiles.SelectMany(m => m.Cells).Select(c => c.TileAssetId));
        tileIds.ExceptWith(project.TileAnimations.SelectMany(a => a.TargetTileIds));
        tileIds.ExceptWith(project.TileFrameTables.SelectMany(t => t.TileIds));
        var tiles = project.Assets.Where(a => tileIds.Contains(a.Id) && a is { IsReservedBlank: false, IsLocked: false }).ToList();
        if (tiles.Count > 0) MetatileBatchReplacer.RemoveTiles(project, tiles[0].Category, tiles);
        return new SetReplaceResult(cellCount, mapCount, unused.Count, old.Count - unused.Count, tiles.Select(t => t.Id).ToList());
    }

    /// <summary>Tiles, turns and palettes of a metatile as text: equal means it looks the same. In a 1x1 project tiles are never shared, so there it is the tile's colours.</summary>
    private static string LookOf(ProjectState project, Metatile metatile) =>
        metatile is { GridSize: 1, Cells: [{ MirrorX: false, MirrorY: false, Rotate: false, PaletteSlotOverride: null } only] } && project.Assets.FirstOrDefault(a => a.Id == only.TileAssetId) is { } tile
        ? Convert.ToBase64String(System.Runtime.InteropServices.MemoryMarshal.AsBytes(TileDeduplicator.SignatureOf(project, tile).AsSpan()))
        : string.Join('|', metatile.Cells.Select(c =>
    {
        var slot = c.PaletteSlotOverride ?? project.Assets.FirstOrDefault(a => a.Id == c.TileAssetId)?.PaletteSlotIndex;
        return $"{c.TileAssetId:N}{(c.MirrorX ? 'x' : '-')}{(c.MirrorY ? 'y' : '-')}{(c.Rotate ? 'r' : '-')}{slot}";
    }));

    /// <summary>"urd_dr": joined up, right and down, with an inner corner down right. "alone": nothing joined.</summary>
    public static string NameOf(byte mask)
    {
        var sides = ((mask & AutoTiler.Up) != 0 ? "u" : "") + ((mask & AutoTiler.Right) != 0 ? "r" : "") + ((mask & AutoTiler.Down) != 0 ? "d" : "") + ((mask & AutoTiler.Left) != 0 ? "l" : "");
        var name = sides.Length == 0 ? "alone" : sides;
        (byte Corner, int Sides, string Name)[] corners =
        [
            (AutoTiler.UpLeft, AutoTiler.Up | AutoTiler.Left, "ul"), (AutoTiler.UpRight, AutoTiler.Up | AutoTiler.Right, "ur"),
            (AutoTiler.DownLeft, AutoTiler.Down | AutoTiler.Left, "dl"), (AutoTiler.DownRight, AutoTiler.Down | AutoTiler.Right, "dr")
        ];
        foreach (var (corner, both, text) in corners)
        {
            if ((mask & both) == both && (mask & corner) == 0) name += $"_{text}";
        }
        return name;
    }
}
