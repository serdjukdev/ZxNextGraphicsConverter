using ZxNext.Core.Quantization;

namespace ZxNext.Core.AtlasSlicer;

/// <summary>
/// Decides which cells/blocks of an atlas slice should default to "included" so the resulting tile
/// (and, in metatile-block mode, metatile) count never exceeds a category's export-index capacity —
/// see <see cref="Export.AssetExportIndexer.MaxAssetsPerCategory"/> (Tile4Bpp only — a real hardware
/// limit, the tilemap's 8-bit tile index) and <see cref="Conversion.MetatileService.MaxPerKind"/>
/// (both Kinds independently, unrelated to bpp). Callers pass <see cref="int.MaxValue"/> for whichever
/// cap doesn't apply to the category/mode being planned (e.g. Tile8Bpp has no tile-count cap at all).
///
/// Purely a COUNT planner — never predicts palette overflow, which stays the existing, independent,
/// import-time-only failure mode (see <c>AssetImporter</c>'s <c>PaletteOverflow</c>/<c>FlatPaletteFull</c>
/// results). A cell/block flagged "free" here (fully transparent, or a within-this-slice duplicate when
/// <c>skipDuplicateCells</c> is on) never consumes budget — mirrors exactly how the real import treats
/// those two cases (<c>RedundantWithReservedBlank</c> / same-batch duplicate skip). Tiles and metatiles the
/// project already has (<see cref="AtlasSliceCache.ExistingTiles"/>) are free too while <c>skipDuplicateCells</c> is on.
/// </summary>
public static class AtlasCapacityPlanner
{
    /// <summary>
    /// Plain (non-metatile) slicing: one unit = one cell. <paramref name="alreadyIncluded"/> (non-null)
    /// seeds a "keep what's already on, fill the rest" pass — used by the Atlas Slicer's "Select all
    /// that fit" button, which must not silently turn OFF something the user deliberately turned ON.
    ///
    /// A fully transparent cell is never auto-included by default — same reasoning as the metatile-block
    /// version's all-transparent block: the reserved blank tile already covers it, so including it adds
    /// nothing, and auto-including every one of them regardless of position looked like arbitrary
    /// scattering. A within-this-atlas DUPLICATE of an already-included real cell is a different case —
    /// it stays free and auto-included, since it visibly represents real content that just happens to be
    /// deduped, not nothing. A cell's signature is only ever committed once it's actually decided to be
    /// included (mirrors the block version — an excluded cell was never really "cut," so it must not make
    /// a later identical cell look like a duplicate of something that doesn't exist).
    /// </summary>
    public static IReadOnlyList<bool> PlanPlainSlice(
        byte[] sourceRgba32, int sourceWidth, int sourceHeight, IReadOnlyList<PixelRect> cellRects,
        bool skipDuplicateCells, int remainingTileCapacity, IReadOnlyList<bool>? alreadyIncluded = null,
        CellSignatureSettings signatureSettings = default, AtlasSliceCache? cache = null)
    {
        var result = new bool[cellRects.Count];
        cache ??= new AtlasSliceCache();
        var seenSignatures = new HashSet<string>(skipDuplicateCells ? cache.ExistingTiles : []);
        var used = 0;

        for (var i = 0; i < cellRects.Count; i++)
        {
            var forcedIncluded = alreadyIncluded is not null && i < alreadyIncluded.Count && alreadyIncluded[i];
            var key = cache.KeyOf(sourceRgba32, sourceWidth, sourceHeight, cellRects[i], signatureSettings);

            if (key is null)
            {
                result[i] = forcedIncluded;
                continue;
            }

            var signature = skipDuplicateCells ? key : null;
            var isDuplicate = signature is not null && seenSignatures.Contains(signature);

            if (isDuplicate || forcedIncluded || used < remainingTileCapacity)
            {
                result[i] = true;
                if (!isDuplicate) used++;
                if (signature is not null) seenSignatures.Add(signature);
            }
        }

        return result;
    }

    /// <summary>
    /// Metatile-block slicing: one unit = one whole NxN block (see <see cref="AtlasSliceParameters.ComputeSubCellRects"/>),
    /// which always consumes exactly one metatile slot when included, plus however many of its
    /// sub-tiles turn out to be genuinely new (not transparent, not a within-this-atlas duplicate of an
    /// EARLIER INCLUDED block's sub-tile — an excluded block's sub-tiles are never "seen" by later
    /// blocks, matching the real importer, which never visits an excluded block's cells at all).
    ///
    /// A block whose sub-tiles are ALL transparent is a special case: the real importer reuses the
    /// project's single reserved blank metatile for it instead of creating a new one (see
    /// <c>MainViewModel.ImportSlicedAsMetatilesAsync</c>), so it never costs a tile or a metatile slot —
    /// but it also never adds anything new (the blank metatile already exists), so it's deliberately NOT
    /// auto-included by default either, only when <paramref name="alreadyIncluded"/> says to keep it on
    /// (the user manually turned it on, or "Select all that fit" is preserving that pick). Auto-including
    /// every blank block by default used to make the default selection look like it was scattered/
    /// prioritizing empty content over real tiles further down — it wasn't prioritized, it just never hit
    /// a cap, which looked wrong even though the accounting was correct.
    /// </summary>
    public static IReadOnlyList<bool> PlanMetatileBlockSlice(
        byte[] sourceRgba32, int sourceWidth, IReadOnlyList<PixelRect> blockRects, int gridSize,
        bool skipDuplicateCells, int remainingTileCapacity, int remainingMetatileCapacity,
        IReadOnlyList<bool>? alreadyIncluded = null, CellSignatureSettings signatureSettings = default, AtlasSliceCache? cache = null)
    {
        var result = new bool[blockRects.Count];
        cache ??= new AtlasSliceCache();
        var seenSignatures = new HashSet<string>(skipDuplicateCells ? cache.ExistingTiles : []);
        var seenMetatileSignatures = new HashSet<string>(skipDuplicateCells ? cache.ExistingMetatiles : []);
        var tilesUsed = 0;
        var metatilesUsed = 0;

        for (var i = 0; i < blockRects.Count; i++)
        {
            var subRects = AtlasSliceParameters.ComputeSubCellRects(blockRects[i], gridSize);
            var forcedIncluded = alreadyIncluded is not null && i < alreadyIncluded.Count && alreadyIncluded[i];
            var (allTransparent, newTileCount, subSignatures, metatileSignature) =
                InspectBlock(sourceRgba32, sourceWidth, subRects, skipDuplicateCells, seenSignatures, signatureSettings, cache);

            if (allTransparent)
            {
                result[i] = forcedIncluded; // never auto-included, never costs anything either way
                continue;
            }

            // A block whose tile composition exactly matches an earlier included block costs no new
            // metatile slot at all — see MainViewModel.ImportSlicedAsMetatilesAsync's whole-block dedup.
            var isDuplicateMetatile = metatileSignature is not null && seenMetatileSignatures.Contains(metatileSignature);
            var metatileCost = isDuplicateMetatile ? 0 : 1;

            var fitsBudget = tilesUsed + newTileCount <= remainingTileCapacity && metatilesUsed + metatileCost <= remainingMetatileCapacity;
            if (forcedIncluded || fitsBudget)
            {
                result[i] = true;
                tilesUsed += newTileCount;
                metatilesUsed += metatileCost;
                foreach (var signature in subSignatures)
                {
                    if (signature is not null) seenSignatures.Add(signature);
                }
                if (metatileSignature is not null) seenMetatileSignatures.Add(metatileSignature);
            }
        }

        return result;
    }

    /// <summary>
    /// The actual tile/metatile cost of exactly the currently-included units (in raster order, respecting
    /// within-atlas dedup exactly like <see cref="PlanMetatileBlockSlice"/> and the real importer do) —
    /// used to hard-block a manual click from turning a unit ON when doing so would exceed either cap
    /// (see <c>AtlasSlicerViewModel.PaintUnits</c>). Always recomputed from scratch against the CANDIDATE
    /// set rather than tracked incrementally, since a single toggle can change how much an unrelated
    /// later unit's duplicates cost.
    /// </summary>
    public static (int TilesUsed, int MetatilesUsed) ComputeMetatileBlockUsage(
        byte[] sourceRgba32, int sourceWidth, IReadOnlyList<PixelRect> blockRects, int gridSize,
        bool skipDuplicateCells, IReadOnlyList<bool> includedUnits, CellSignatureSettings signatureSettings = default, AtlasSliceCache? cache = null)
    {
        cache ??= new AtlasSliceCache();
        var seenSignatures = new HashSet<string>(skipDuplicateCells ? cache.ExistingTiles : []);
        var seenMetatileSignatures = new HashSet<string>(skipDuplicateCells ? cache.ExistingMetatiles : []);
        var tilesUsed = 0;
        var metatilesUsed = 0;

        for (var i = 0; i < blockRects.Count; i++)
        {
            if (i >= includedUnits.Count || !includedUnits[i]) continue;

            var subRects = AtlasSliceParameters.ComputeSubCellRects(blockRects[i], gridSize);
            var (allTransparent, newTileCount, subSignatures, metatileSignature) =
                InspectBlock(sourceRgba32, sourceWidth, subRects, skipDuplicateCells, seenSignatures, signatureSettings, cache);
            if (allTransparent) continue;

            var isDuplicateMetatile = metatileSignature is not null && seenMetatileSignatures.Contains(metatileSignature);
            tilesUsed += newTileCount;
            if (!isDuplicateMetatile) metatilesUsed += 1;
            foreach (var signature in subSignatures)
            {
                if (signature is not null) seenSignatures.Add(signature);
            }
            if (metatileSignature is not null) seenMetatileSignatures.Add(metatileSignature);
        }

        return (tilesUsed, metatilesUsed);
    }

    /// <summary>Plain-slicing counterpart of <see cref="ComputeMetatileBlockUsage"/> — how many tiles exactly the currently-included cells would cost.</summary>
    public static int ComputePlainSliceUsage(
        byte[] sourceRgba32, int sourceWidth, int sourceHeight, IReadOnlyList<PixelRect> cellRects,
        bool skipDuplicateCells, IReadOnlyList<bool> includedUnits, CellSignatureSettings signatureSettings = default, AtlasSliceCache? cache = null)
    {
        cache ??= new AtlasSliceCache();
        var seenSignatures = new HashSet<string>(skipDuplicateCells ? cache.ExistingTiles : []);
        var used = 0;

        for (var i = 0; i < cellRects.Count; i++)
        {
            if (i >= includedUnits.Count || !includedUnits[i]) continue;

            var key = cache.KeyOf(sourceRgba32, sourceWidth, sourceHeight, cellRects[i], signatureSettings);
            var isFree = key is null || (skipDuplicateCells && !seenSignatures.Add(key));
            if (!isFree) used++;
        }

        return used;
    }

    /// <summary>Reads one block's sub-tiles (WITHOUT committing anything to <paramref name="seenSignatures"/> — the caller decides whether this block ends up included before doing that): whether every sub-tile is transparent, how many are genuinely new (not transparent, not already in <paramref name="seenSignatures"/>), each sub-tile's signature (null for a transparent one, or when duplicate-skipping is off) for the caller to commit afterward, and a whole-block MetatileSignature (null when duplicate-skipping is off) built from those same per-cell signatures — a transparent cell always contributes the same placeholder token since it resolves to the one shared reserved-blank tile at import time, matching MainViewModel.ImportSlicedAsMetatilesAsync's own whole-block dedup key.</summary>
    private static (bool AllTransparent, int NewTileCount, string?[] SubSignatures, string? MetatileSignature) InspectBlock(
        byte[] sourceRgba32, int sourceWidth, IReadOnlyList<PixelRect> subRects, bool skipDuplicateCells, HashSet<string> seenSignatures,
        CellSignatureSettings signatureSettings, AtlasSliceCache cache)
    {
        var sourceHeight = sourceRgba32.Length / 4 / sourceWidth;
        var subSignatures = new string?[subRects.Count];
        var inThisBlock = new HashSet<string>(); // a tile repeated inside the block is one tile too, as on import
        var newTileCount = 0;
        var allTransparent = true;

        for (var s = 0; s < subRects.Count; s++)
        {
            var key = cache.KeyOf(sourceRgba32, sourceWidth, sourceHeight, subRects[s], signatureSettings);
            if (key is null) continue; // never costs a slot, never needs a signature

            allTransparent = false;
            var signature = skipDuplicateCells ? key : null;
            subSignatures[s] = signature;
            var isDuplicate = signature is not null && (seenSignatures.Contains(signature) || !inThisBlock.Add(signature));
            if (!isDuplicate) newTileCount++;
        }

        var metatileSignature = skipDuplicateCells
            ? AtlasSliceCache.MetatileKey(subSignatures)
            : null;

        return (allTransparent, newTileCount, subSignatures, metatileSignature);
    }
}
