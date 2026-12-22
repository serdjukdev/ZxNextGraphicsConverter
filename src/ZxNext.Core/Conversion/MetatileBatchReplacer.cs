using System.Runtime.InteropServices;
using ZxNext.Core.AtlasSlicer;
using ZxNext.Core.Export;
using ZxNext.Core.Model;
using ZxNext.Core.PaletteAllocation;
using ZxNext.Core.Project;
using ZxNext.Core.Quantization;

namespace ZxNext.Core.Conversion;

/// <summary>One pair: the metatile and the place its new picture is cut from (top left corner, source pixels).</summary>
public sealed record MetatilePicture(Metatile Metatile, SourceImage Source, byte[] Rgba32, int Width, int Height, int X, int Y);

/// <summary>How the new pictures are converted. MaxColors: limit per 8x8 tile. AllowFlips: a 4bpp tile may also be shared mirrored or rotated.</summary>
public sealed record MetatileBatchSettings(DitherMode Dither, StretchMode Stretch, int MaxColors, bool AllowFlips = false);

/// <param name="Error">Why nothing was changed.</param>
/// <param name="MetatilesChanged">Metatiles that look different now (a pair with the same picture changes nothing).</param>
/// <param name="Replaced">New tiles that took the place of an old one: same id, name and position.</param>
/// <param name="Created">New tiles added at the end.</param>
/// <param name="Removed">Old tiles nobody shows any more.</param>
/// <param name="ReducedTiles">New tiles that had more colours than allowed.</param>
/// <param name="CellsLeavingAnimation">Cells that showed a tile an animation replaces and stop moving.</param>
/// <param name="FreeTileSlots">Free tile slots afterwards, null = no limit (8bpp).</param>
public sealed record MetatileBatchResult(
    string? Error, int MetatilesChanged, IReadOnlyList<GraphicsAsset> Replaced, IReadOnlyList<GraphicsAsset> Created,
    IReadOnlyList<Guid> Removed, int ReducedTiles, int CellsLeavingAnimation, int? FreeTileSlots)
{
    public bool Success => Error is null;
}

/// <summary>
/// Gives many metatiles new pictures in one go. The metatiles keep their id, name and index, so maps do
/// not change. All new 8x8 pieces are worked out together: equal ones become one tile, a tile the project
/// already has is reused, and old tiles nobody shows any more make room before the new ones go in.
/// Never touched: the blank, locked tiles, tiles an animation replaces, tiles other metatiles show.
/// </summary>
public static class MetatileBatchReplacer
{
    private sealed record Piece(MetatilePicture Picture, Metatile Metatile, int Index, PixelRect Rect, byte[] Rgba, GraphicsAsset? OldTile, string Key, bool IsTransparent, bool IsReduced)
    {
        public MetatileCell Cell => Metatile.Cells[Index];
        public bool Priority => OldTile is { IsPriority: true };
    }

    /// <summary>What <see cref="Apply"/> would do. Runs on a copy, the project is not changed.</summary>
    public static MetatileBatchResult Plan(ProjectState project, IReadOnlyList<MetatilePicture> pictures, MetatileBatchSettings settings) =>
        Run(CopyTiles(project), pictures, settings);

    /// <summary>All or nothing: tried on a copy first, and on failure the project stays as it was.</summary>
    public static MetatileBatchResult Apply(ProjectState project, IReadOnlyList<MetatilePicture> pictures, MetatileBatchSettings settings)
    {
        var plan = Plan(project, pictures, settings);
        return plan.Success ? Run(project, pictures, settings) : plan;
    }

    internal static MetatileBatchResult Run(ProjectState project, IReadOnlyList<MetatilePicture> pictures, MetatileBatchSettings settings)
    {
        if (pictures.Count == 0) return Fail("No pictures assigned.");

        var category = MetatileImageReplacer.TileCategoryOf(pictures[0].Metatile);
        var rootPath = category.ToFolderPath();
        // 1x1 project: every metatile owns its tile, so tiles are never shared there.
        var share = project.MetatileGridSize != 1;
        var stretches = pictures.GroupBy(p => p.Source.Id).ToDictionary(g => g.Key, g => LevelStretch.Measure(g.First().Rgba32, settings.Stretch));

        var pieces = new List<Piece>();
        foreach (var picture in pictures) pieces.AddRange(PiecesOf(project, picture, category, stretches[picture.Source.Id], settings));
        pieces.RemoveAll(p => AlreadyShows(project, p));
        var changedMetatiles = pieces.Select(p => p.Metatile.Id).Distinct().Count();

        // Which old tiles nobody needs once the pieces are in place.
        var changedCells = pieces.Select(p => p.Cell).ToHashSet<MetatileCell>(ReferenceEqualityComparer.Instance);
        var animated = project.TileAnimations.SelectMany(a => a.TargetTileIds).ToHashSet();
        var keep = project.Metatiles.SelectMany(m => m.Cells).Where(c => !changedCells.Contains(c)).Select(c => c.TileAssetId).ToHashSet();
        keep.UnionWith(animated);
        keep.UnionWith(project.TileFrameTables.SelectMany(t => t.TileIds));

        // Shared tiles: the key of the tile each piece will show, and how it is turned.
        var shown = new Dictionary<Piece, (string Key, int Turn)>(ReferenceEqualityComparer.Instance);
        var tileByKey = new Dictionary<string, Guid>();
        if (share)
        {
            var existing = ExistingTileIndex.Build(project, category, rootPath, null).Tiles;
            var turns = settings.AllowFlips && category == AssetCategory.Tile4Bpp ? 8 : 1;
            var newKeys = new HashSet<string>();
            foreach (var piece in pieces.Where(p => !p.IsTransparent))
            {
                var turn = Enumerable.Range(0, turns).FirstOrDefault(t => TurnedKey(piece.Key, t) is var k && (existing.ContainsKey(k) || newKeys.Contains(k)), -1);
                var key = TurnedKey(piece.Key, Math.Max(0, turn));
                if (turn < 0) newKeys.Add(key);
                shown[piece] = (key, Math.Max(0, turn));
                if (existing.TryGetValue(key, out var id)) tileByKey[key] = id;
            }
            keep.UnionWith(tileByKey.Values);
        }

        var freed = pieces.Select(p => p.OldTile).OfType<GraphicsAsset>().DistinctBy(t => t.Id)
            .Where(t => t is { IsReservedBlank: false, IsLocked: false } && !keep.Contains(t.Id))
            .OrderBy(t => t.SortIndex)
            .ToList();
        var leaving = pieces.Count(p => p.OldTile is { } t && animated.Contains(t.Id));
        var rootCountBefore = RootCount(project, category, rootPath);

        RemoveTiles(project, category, freed);

        // One new tile per distinct piece. It takes over the old tile of its own cell when that one is
        // free, else any other freed tile, so export indices move as little as possible.
        var needed = new List<Piece>();
        foreach (var piece in pieces)
        {
            if (piece.IsTransparent && (share || !freed.Contains(piece.OldTile!))) continue; // shows the blank tile
            if (share && (tileByKey.ContainsKey(shown[piece].Key) || needed.Any(n => n.Key == shown[piece].Key))) continue;
            needed.Add(piece);
        }
        var unclaimed = freed.ToList();
        var identities = new GraphicsAsset?[needed.Count];
        for (var i = 0; i < needed.Count; i++)
        {
            if (needed[i].OldTile is { } own && unclaimed.Remove(own)) identities[i] = own;
        }
        for (var i = 0; i < needed.Count && unclaimed.Count > 0; i++)
        {
            if (identities[i] is not null) continue;
            identities[i] = unclaimed[0];
            unclaimed.RemoveAt(0);
        }

        var replaced = new List<GraphicsAsset>();
        var created = new List<GraphicsAsset>();
        var tileOfPiece = new Dictionary<Piece, Guid>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < needed.Count; i++)
        {
            var piece = needed[i];
            var identity = identities[i];
            var result = ImportPiece(project, piece, identity, category, rootPath, stretches[piece.Picture.Source.Id], settings);
            if (!result.Success && result.Reason == ImportFailureReason.PaletteOverflow && !TileBankPalette.AnyOverride(project)
                && PaletteBankOptimizer.Optimize(project, category).Success)
            {
                result = ImportPiece(project, piece, identity, category, rootPath, stretches[piece.Picture.Source.Id], settings);
            }
            if (result.Asset is not { } tile || !result.Success)
            {
                return Fail(result.Reason is ImportFailureReason.PaletteOverflow or ImportFailureReason.FlatPaletteFull
                    ? $"No palette has room for the colours of '{piece.Metatile.Name}'. Lower the colours per tile, or replace fewer metatiles."
                    : $"'{piece.Metatile.Name}': {result.Error}");
            }

            if (identity is not null)
            {
                tile.Name = identity.Name;
                tile.SortIndex = identity.SortIndex;
                tile.IsMapRepresentative = identity.IsMapRepresentative;
                replaced.Add(tile);
            }
            else
            {
                created.Add(tile);
                // A 1x1 project's import also makes a metatile for the new tile: not wanted, this one shows it.
                if (!share) project.Metatiles.RemoveAll(m => m.Id != piece.Metatile.Id && m.Cells.Any(c => c.TileAssetId == tile.Id));
            }

            if (share) tileByKey[piece.Key] = tile.Id;
            else tileOfPiece[piece] = tile.Id;
        }

        var rootCount = RootCount(project, category, rootPath);
        if (category == AssetCategory.Tile4Bpp && rootCount > AssetExportIndexer.MaxAssetsPerCategory && rootCount > rootCountBefore)
        {
            return Fail($"Not enough tile slots: {rootCount - AssetExportIndexer.MaxAssetsPerCategory} too many (the limit is {AssetExportIndexer.MaxAssetsPerCategory} tiles).");
        }

        var blankId = ReservedBlankAssetService.EnsureBlankTile(project, category).Id;
        foreach (var piece in pieces)
        {
            var cell = piece.Cell;
            cell.TileAssetId = tileOfPiece.TryGetValue(piece, out var ownId) ? ownId
                : piece.IsTransparent ? blankId
                : tileByKey[shown[piece].Key];
            var turn = shown.TryGetValue(piece, out var look) ? look.Turn : 0;
            cell.MirrorX = (turn & 1) != 0;
            cell.MirrorY = (turn & 2) != 0;
            cell.Rotate = (turn & 4) != 0;
            cell.PaletteSlotOverride = null;
        }

        return new MetatileBatchResult(null, changedMetatiles, replaced, created, unclaimed.Select(t => t.Id).ToList(),
            needed.Count(p => p.IsReduced), leaving,
            category == AssetCategory.Tile4Bpp ? Math.Max(0, AssetExportIndexer.MaxAssetsPerCategory - rootCount) : null);
    }

    private static MetatileBatchResult Fail(string error) => new(error, 0, [], [], [], 0, 0, null);

    private static int RootCount(ProjectState project, AssetCategory category, string rootPath) =>
        project.Assets.Count(a => a.Category == category && a.FolderPath == rootPath);

    /// <summary>In: one pair. Out: its 8x8 pieces converted to Next colours, in cell order.</summary>
    private static IEnumerable<Piece> PiecesOf(ProjectState project, MetatilePicture picture, AssetCategory category, LevelStretch stretch, MetatileBatchSettings settings)
    {
        var metatile = project.Metatiles.First(m => m.Id == picture.Metatile.Id);
        var (tileWidth, tileHeight) = category.CellSize();
        for (var i = 0; i < metatile.Cells.Count; i++)
        {
            var rect = new PixelRect(picture.X + i % metatile.GridSize * tileWidth, picture.Y + i / metatile.GridSize * tileHeight, tileWidth, tileHeight);
            var rgba = PixelRectExtractor.ExtractPadded(picture.Rgba32, picture.Width, picture.Height, rect);
            var oldTile = project.Assets.FirstOrDefault(a => a.Id == metatile.Cells[i].TileAssetId);

            // The same conversion the import runs, so equal keys mean equal tiles.
            var colors = NextDitherer.Apply(stretch.Apply(rgba), tileWidth, tileHeight, settings.Dither);
            var isReduced = colors.Where((_, p) => rgba[p * 4 + 3] >= 128).Distinct().Count() > settings.MaxColors;
            colors = ColorReducer.Reduce(colors, settings.MaxColors);
            var priorityBit = oldTile is { IsPriority: true } ? 0x200 : 0;
            var key = new char[colors.Length];
            for (var p = 0; p < key.Length; p++) key[p] = rgba[p * 4 + 3] < 128 ? '\uFFFF' : (char)(colors[p].ToNineBitValue() | priorityBit);

            yield return new Piece(picture, metatile, i, rect, rgba, oldTile, KeyOf(key), key.All(c => c == '\uFFFF'), isReduced);
        }
    }

    /// <summary>Same format as the keys of <see cref="ExistingTileIndex"/>.</summary>
    private static string KeyOf(ReadOnlySpan<char> signature) => Convert.ToBase64String(MemoryMarshal.AsBytes(signature));

    /// <summary>In: the key of a picture, a turn (bits: mirror X, mirror Y, rotate). Out: the key of the tile that shows the picture when drawn with that turn.</summary>
    private static string TurnedKey(string key, int turn)
    {
        if (turn == 0) return key;
        bool mirrorX = (turn & 1) != 0, mirrorY = (turn & 2) != 0, rotate = (turn & 4) != 0;
        var bytes = Convert.FromBase64String(key);
        ReadOnlySpan<char> picture = MemoryMarshal.Cast<byte, char>(bytes);
        const int size = 8;
        var tile = new char[picture.Length];
        for (var i = 0; i < tile.Length; i++)
        {
            // The hardware order: rotate flips the meaning of mirror X.
            var x = mirrorX ^ rotate ? size - 1 - i % size : i % size;
            var y = mirrorY ? size - 1 - i / size : i / size;
            tile[rotate ? x * size + y : y * size + x] = picture[i];
        }
        return KeyOf(tile);
    }

    /// <summary>True when the cell already shows exactly this piece, so its tile (and its animation) can stay.</summary>
    private static bool AlreadyShows(ProjectState project, Piece piece)
    {
        var cell = piece.Cell;
        return piece.OldTile is { } tile && !cell.MirrorX && !cell.MirrorY && !cell.Rotate
            && (cell.PaletteSlotOverride is null || cell.PaletteSlotOverride == tile.PaletteSlotIndex)
            && KeyOf(TileDeduplicator.SignatureOf(project, tile)) == piece.Key;
    }

    /// <summary>Removes the tiles and gives back the palette colours only they used.</summary>
    internal static void RemoveTiles(ProjectState project, AssetCategory category, List<GraphicsAsset> tiles)
    {
        if (tiles.Count == 0) return;
        foreach (var tile in tiles) project.RemoveAsset(tile.Id);

        if (!category.UsesPaletteBank())
        {
            foreach (var folder in tiles.Select(t => t.FolderPath).Distinct()) project.CompactFlatPalette(category, folder);
            return;
        }

        // Cells with a palette override rely on palette numbers and positions: nothing may move then.
        if (TileBankPalette.AnyOverride(project)) return;
        foreach (var slot in tiles.Select(t => t.PaletteSlotIndex).Distinct()) project.CompactPaletteBankSlot(category, slot);
        project.CompactPaletteBank(category);
    }

    /// <summary>In: the piece, the freed tile whose id and folder it takes over (null = a tile of its own).</summary>
    private static ImportResult ImportPiece(ProjectState project, Piece piece, GraphicsAsset? identity, AssetCategory category, string rootPath,
        LevelStretch stretch, MetatileBatchSettings settings)
    {
        var source = new SourceImage
        {
            Id = piece.Picture.Source.Id,
            FileName = identity?.Name ?? $"{piece.Metatile.Name}_c{piece.Index + 1}",
            FilePath = piece.Picture.Source.FilePath,
            Width = piece.Rect.Width,
            Height = piece.Rect.Height
        };
        return AssetImporter.Import(project, source, piece.Rgba, category, identity?.FolderPath ?? rootPath, settings.Dither, settings.MaxColors,
            piece.Rect.X, piece.Rect.Y, replacingAssetId: identity?.Id, priority: piece.Priority, stretch: stretch);
    }

    /// <summary>A copy to try the change on. Tiles, metatiles and tile palettes are copied, everything else is only read and stays shared.</summary>
    internal static ProjectState CopyTiles(ProjectState project)
    {
        var copy = new ProjectState { MetatileGridSize = project.MetatileGridSize };
        copy.Tile4BppBank.RestoreSlots(project.Tile4BppBank.Slots.Select(s => s.Slots.ToList()));
        foreach (var (path, palette) in project.Tile8BppFolderPalettes)
        {
            var paletteCopy = new NextPalette(palette.Capacity, palette.TransparentIndex);
            for (var i = 0; i < palette.Capacity; i++) paletteCopy.SetAt(i, palette.Slots[i]);
            copy.Tile8BppFolderPalettes[path] = paletteCopy;
        }

        copy.Assets.AddRange(project.Assets.Select(a => TileDeduplicator.IsTileCategory(a.Category) ? CopyOf(a) : a));
        copy.Metatiles.AddRange(project.Metatiles.Select(m => new Metatile
        {
            Id = m.Id,
            Name = m.Name,
            Kind = m.Kind,
            GridSize = m.GridSize,
            SortIndex = m.SortIndex,
            IsReservedBlank = m.IsReservedBlank,
            Cells = m.Cells.Select(c => new MetatileCell
            {
                TileAssetId = c.TileAssetId,
                MirrorX = c.MirrorX,
                MirrorY = c.MirrorY,
                Rotate = c.Rotate,
                PaletteSlotOverride = c.PaletteSlotOverride
            }).ToList()
        }));
        copy.Maps.AddRange(project.Maps);
        copy.Templates.AddRange(project.Templates);
        copy.TileAnimations.AddRange(project.TileAnimations);
        copy.TileFrameTables.AddRange(project.TileFrameTables);
        return copy;
    }

    private static GraphicsAsset CopyOf(GraphicsAsset a) => new()
    {
        Id = a.Id,
        Name = a.Name,
        Category = a.Category,
        Width = a.Width,
        Height = a.Height,
        PackedPixelData = (byte[])a.PackedPixelData.Clone(),
        FolderPath = a.FolderPath,
        SortIndex = a.SortIndex,
        PaletteSlotIndex = a.PaletteSlotIndex,
        DitherMode = a.DitherMode,
        StretchMode = a.StretchMode,
        SourceImageId = a.SourceImageId,
        SourceOffsetX = a.SourceOffsetX,
        SourceTurn = a.SourceTurn,
        SourceOffsetY = a.SourceOffsetY,
        SourceCropWidth = a.SourceCropWidth,
        SourceCropHeight = a.SourceCropHeight,
        IsReservedBlank = a.IsReservedBlank,
        IsLocked = a.IsLocked,
        IsPriority = a.IsPriority,
        IsMapRepresentative = a.IsMapRepresentative
    };
}
