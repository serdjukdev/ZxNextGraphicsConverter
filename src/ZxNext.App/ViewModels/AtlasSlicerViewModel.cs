using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using ZxNext.Core.AtlasSlicer;
using ZxNext.Core.Conversion;
using ZxNext.Core.Export;
using ZxNext.Core.Model;
using ZxNext.Core.Project;
using ZxNext.Core.Quantization;
using ZxNext.Core.Settings;

namespace ZxNext.App.ViewModels;

/// <summary>Backs the atlas-slicer dialog: lets the user set offset/spacing for cutting an oversized dropped image into fixed-size cells, with a live cell count.</summary>
public partial class AtlasSlicerViewModel : ObservableObject
{
    private readonly ProjectState _project;
    private readonly AssetCategory _category;
    private readonly byte[] _sourceRgba32;

    /// <summary>Fixed for the whole dialog session — whether the target category already has a designated transparent tile doesn't change while slicing/import parameters are being tweaked, only whether the CURRENT slice contains one does (see <see cref="RecomputeCellCount"/>).</summary>
    private readonly bool _categoryAlreadyHasTransparentTile;

    /// <summary>
    /// Tile4Bpp/Tile8Bpp always have a designated transparent tile now — the auto-generated reserved
    /// blank (see ReservedBlankAssetService) — and any fully-transparent cell in the slice gets silently
    /// skipped as a redundant duplicate on import (AssetImporter.Import), never landing in the imported
    /// list this checkbox's "move to front" logic scans. So for these two categories the checkbox would
    /// always be offering something that can no longer actually happen; suppress it entirely rather than
    /// show a control with nothing left to do. Sprite4Bpp/Sprite8Bpp have no such concept and keep the
    /// checkbox working exactly as before.
    /// </summary>
    private readonly bool _categoryHasReservedBlankConcept;

    /// <summary>Dither + stretch the import will use (Settings defaults), so duplicates are judged on Next colours exactly as the import does.</summary>
    private readonly CellSignatureSettings _signatureSettings;

    /// <summary>Cell keys of this picture and the tiles/metatiles the project already has, worked out once.</summary>
    private readonly AtlasSliceCache _cache;

    private readonly int _tileCellWidth;
    private readonly int _tileCellHeight;

    /// <summary>
    /// <see cref="int.MaxValue"/> (no cap) for every category except Tile4Bpp — a real hardware limit
    /// (the tilemap's 8-bit tile index, see <see cref="AssetExportIndexer.MaxAssetsPerCategory"/>).
    /// Tile8Bpp (a software layer) has no equivalent tile-count cap. Snapshotted once at dialog-open —
    /// nothing else can change the project's asset count while this modal dialog is open.
    /// </summary>
    private readonly int _remainingTileCapacity;

    /// <summary>
    /// <see cref="int.MaxValue"/> (no cap) for every category except Tile4Bpp/Tile8Bpp — the metatile
    /// cap (<see cref="MetatileService.MaxPerKind"/>) is independent of bpp/tile-count, one per Kind.
    /// Only actually applied when <see cref="SliceIntoMetatileBlocks"/> is on (plain slicing never
    /// creates metatiles).
    /// </summary>
    private readonly int _remainingMetatileCapacity;

    public WriteableBitmap SourcePreview { get; }
    public int SourceWidth { get; }
    public int SourceHeight { get; }

    [ObservableProperty]
    private int cellWidth;

    [ObservableProperty]
    private int cellHeight;

    /// <summary>Only Tile4Bpp/Tile8Bpp can slice straight into auto-created metatiles — sprites and Layer2 have no metatile concept. Also false for a GridSize=1 project — see the constructor.</summary>
    public bool SupportsMetatileBlockSlicing { get; }

    [ObservableProperty]
    private bool sliceIntoMetatileBlocks;

    /// <summary>
    /// The project's locked <see cref="ProjectState.MetatileGridSize"/> (2 or 4), set from the constructor.
    /// Null only for a legacy project whose once-per-load MetatileGridSizeWindow prompt (see MainWindow)
    /// got cancelled — metatile-block slicing stays unavailable for the rest of this dialog session then.
    /// </summary>
    public int? ResolvedGridSize { get; }

    [ObservableProperty]
    private int offsetLeft;

    [ObservableProperty]
    private int offsetTop;

    [ObservableProperty]
    private int spacing;

    [ObservableProperty]
    private int cellCount;

    /// <summary>When true, a cell that looks the same on the Next as an earlier cell of this slice, or as a tile already in the target folder, is not imported again. Off by default in frame mode, where it also adds the frame table to the export.</summary>
    [ObservableProperty]
    private bool skipDuplicateCells = true;

    public string SkipDuplicatesLabel => IsFrameMode
        ? "Skip duplicate tiles and export a frame table"
        : "Skip duplicate cells (identical on the Next: imported only once)";

    /// <summary>True when slicing into a Tile4Bpp sub-folder: the unit is one animation frame, there is no tile limit.</summary>
    public bool IsFrameMode { get; }

    /// <summary>False when the folder already fixes the frame size (its frame table or animation target).</summary>
    public bool CanEditFrameSize { get; }

    public string UnitsFoundLabel => IsFrameMode ? "Frames found: " : "Cells found: ";

    /// <summary>Frame size in tiles as typed; <see cref="FrameColumns"/>/<see cref="FrameRows"/> are the usable values.</summary>
    [ObservableProperty]
    private int frameWidthTiles = 1;

    [ObservableProperty]
    private int frameHeightTiles = 1;

    private const int MaxFrameTiles = 32;
    public int FrameColumns => Math.Clamp(FrameWidthTiles, 1, MaxFrameTiles);
    public int FrameRows => Math.Clamp(FrameHeightTiles, 1, MaxFrameTiles);

    /// <summary>Colour keys of the tiles already in the target folder (frame mode only).</summary>
    private readonly IReadOnlyCollection<string> _existingFrameTiles = [];

    /// <summary>Only meaningful (and only shown) when <see cref="CanOfferTransparentTileFirst"/> is true — see <see cref="ZxNext.App.ViewModels.MainViewModel.ImportSlicedAsync"/> for what actually happens with it.</summary>
    [ObservableProperty]
    private bool placeTransparentTileFirst = true;

    /// <summary>The checkbox only has anything to offer when the target category doesn't already have a designated transparent tile AND the current slice (at today's offset/spacing) actually contains one — recomputed alongside <see cref="CellCount"/> since both depend on the same cell rects.</summary>
    [ObservableProperty]
    private bool canOfferTransparentTileFirst;

    /// <summary>
    /// Per-unit include/exclude flags, always present and always toggleable regardless of category —
    /// clicking a cell/block in the preview flips its entry, dragging paints it (see <see cref="PaintUnits"/>). Index-aligned
    /// with <see cref="ComputeCellRects"/> in plain mode, or with the block rects in metatile-block mode.
    /// Defaults to a capacity-aware top-down fill only for categories/modes with an applicable cap (see
    /// <see cref="_remainingTileCapacity"/>/<see cref="_remainingMetatileCapacity"/>); everywhere else,
    /// everything simply starts included.
    /// </summary>
    [ObservableProperty]
    private IReadOnlyList<bool> includedUnits = [];

    /// <summary>Human-readable "N/M selected[, capacity left]" line, recomputed alongside <see cref="IncludedUnits"/>.</summary>
    [ObservableProperty]
    private string selectionStatusText = "";

    /// <summary>When true, a trailing row/column that doesn't fully fit the cell size is kept (padded with transparent pixels) instead of dropped — see <see cref="AtlasSliceParameters.PadIncompleteEdgeCells"/>. Only meaningful for plain slicing; see <see cref="CanPadIncompleteEdgeCells"/>.</summary>
    [ObservableProperty]
    private bool padIncompleteEdgeCells;

    /// <summary>Hides/disables the padding checkbox in metatile-block mode — blocks there must still fully fit, no padding scope applies.</summary>
    public bool CanPadIncompleteEdgeCells => !SliceIntoMetatileBlocks;

    public AtlasSlicerViewModel(WriteableBitmap preview, int sourceWidth, int sourceHeight, int cellWidth, int cellHeight,
        ProjectState project, AssetCategory category, byte[] sourceRgba32, string folderPath)
    {
        SourcePreview = preview;
        SourceWidth = sourceWidth;
        SourceHeight = sourceHeight;
        _tileCellWidth = cellWidth;
        _tileCellHeight = cellHeight;
        CellWidth = cellWidth;
        CellHeight = cellHeight;
        _project = project;
        _category = category;
        _sourceRgba32 = sourceRgba32;
        var settings = AppSettingsStore.Load();
        _signatureSettings = new CellSignatureSettings(settings.DefaultDitherMode ?? DitherMode.None,
            LevelStretch.Measure(sourceRgba32, settings.DefaultStretchMode ?? StretchMode.Off));
        var existing = ExistingTileIndex.Build(project, category, folderPath, project.MetatileGridSize);
        _cache = new AtlasSliceCache(existing.Tiles.Keys.ToList(), existing.Metatiles.Keys.ToList());
        _categoryAlreadyHasTransparentTile = TransparentTileDetector.CategoryAlreadyHasTransparentTile(project, category);
        _categoryHasReservedBlankConcept = category is AssetCategory.Tile4Bpp or AssetCategory.Tile8Bpp;
        // Not offered for GridSize=1: a 1x1 "block" is identical to a plain tile slice, and
        // AssetImporter.Import already auto-creates the matching 1x1 metatile for every plain-sliced tile
        // in that mode — block-mode would just create a second, duplicate metatile per tile. Also never
        // offered when slicing into a Tile8Bpp sub-folder: those tiles are excluded from the Metatile
        // Editor's tile palette entirely (see MetatileEditorViewModel.RefreshTilePalette's remarks — a
        // sub-folder tile's exported label is a per-file LOCAL index, which would never match the
        // project-wide tileIndex byte a metatile cell actually needs), so auto-building a metatile from
        // them here would create exactly the same trap through a different door.
        IsFrameMode = category.IsRawTileBankFolder(folderPath);
        var frameTable = IsFrameMode ? TileFrameTableService.For(project, folderPath) : null;
        var animationTarget = IsFrameMode ? TileAnimationService.For(project, folderPath) : null;
        CanEditFrameSize = frameTable is null && animationTarget is null;
        if (IsFrameMode)
        {
            _existingFrameTiles = FrameBankSlicer.ExistingTiles(project, folderPath).Keys;
            SkipDuplicateCells = frameTable is not null;
            (FrameWidthTiles, FrameHeightTiles) = InitialFrameSize(frameTable, animationTarget);
        }

        var isSubfolder = category.SubfoldersShareOneExportRow() && folderPath != category.ToFolderPath();
        SupportsMetatileBlockSlicing = category is AssetCategory.Tile4Bpp or AssetCategory.Tile8Bpp && project.MetatileGridSize != 1 && !isSubfolder;
        ResolvedGridSize = project.MetatileGridSize;

        // Root-folder tiles only: a Tile4Bpp sub-folder is an animation frame bank whose tiles are never
        // placeable and never take a tilemap tile index, so they must not eat this budget (the export-side
        // check, AssetExportIndexer.PlacementExceedsExportableCap, counts root-only for the same reason).
        _remainingTileCapacity = category == AssetCategory.Tile4Bpp && !IsFrameMode
            ? AssetExportIndexer.MaxAssetsPerCategory - project.Assets.Count(a => a.Category == category && a.FolderPath == category.ToFolderPath())
            : int.MaxValue;
        _remainingMetatileCapacity = category is AssetCategory.Tile4Bpp or AssetCategory.Tile8Bpp
            ? MetatileService.MaxPerKind - project.Metatiles.Count(m => m.Kind == (category == AssetCategory.Tile4Bpp ? MetatileKind.FourBpp : MetatileKind.EightBpp))
            : int.MaxValue;

        RecomputeCellCount();
    }

    /// <summary>The folder's own frame size, else the project's metatile size when the picture divides into it, else 1x1.</summary>
    private (int Columns, int Rows) InitialFrameSize(TileFrameTable? table, TileAnimation? target)
    {
        if (table is not null) return (table.FrameColumns, table.FrameRows);
        if (target is not null)
        {
            var side = (int)Math.Sqrt(target.TargetTileIds.Count);
            return side > 0 && side * side == target.TargetTileIds.Count ? (side, side) : (1, 1);
        }

        var grid = _project.MetatileGridSize ?? 1;
        return SourceWidth % (grid * _tileCellWidth) == 0 && SourceHeight % (grid * _tileCellHeight) == 0 ? (grid, grid) : (1, 1);
    }

    partial void OnFrameWidthTilesChanged(int value) => ApplyFrameSize();
    partial void OnFrameHeightTilesChanged(int value) => ApplyFrameSize();

    private void ApplyFrameSize()
    {
        CellWidth = FrameColumns * _tileCellWidth;
        CellHeight = FrameRows * _tileCellHeight;
        RecomputeCellCount();
    }

    partial void OnOffsetLeftChanged(int value) => RecomputeCellCount();
    partial void OnOffsetTopChanged(int value) => RecomputeCellCount();
    partial void OnSpacingChanged(int value) => RecomputeCellCount();
    partial void OnSkipDuplicateCellsChanged(bool value) => RecomputeIncludedUnits();
    partial void OnPadIncompleteEdgeCellsChanged(bool value) => RecomputeCellCount();
    partial void OnIncludedUnitsChanged(IReadOnlyList<bool> value) => UpdateSelectionStatusText();

    /// <summary>
    /// Toggling on with a still-unknown <see cref="ResolvedGridSize"/> (a legacy project whose load-time
    /// prompt got cancelled) leaves the cell size untouched — the code-behind reverts the checkbox back to
    /// false right away in that case (see AtlasSlicerWindow.MetatileBlocksCheckBox_OnChecked).
    /// </summary>
    partial void OnSliceIntoMetatileBlocksChanged(bool value)
    {
        if (value && ResolvedGridSize is { } gridSize)
        {
            CellWidth = 8 * gridSize;
            CellHeight = 8 * gridSize;
        }
        else if (!value)
        {
            CellWidth = _tileCellWidth;
            CellHeight = _tileCellHeight;
        }

        if (value) PadIncompleteEdgeCells = false; // no padding scope in block mode — avoid stale state leaking into the big-block grid
        OnPropertyChanged(nameof(CanPadIncompleteEdgeCells));
        RecomputeCellCount();
    }

    private bool _strokeActive;

    /// <summary>What the current stroke sets: the opposite of the first unit it touched. Null until it touches one.</summary>
    private bool? _strokeValue;

    /// <summary>Units this stroke already handled, refused ones included.</summary>
    private readonly HashSet<int> _strokeUnits = [];
    private int _strokeRefused;

    /// <summary>Mouse button pressed on the preview: starts a select/deselect stroke. A plain click is a stroke over one unit.</summary>
    public void BeginStroke()
    {
        _strokeActive = true;
        _strokeValue = null;
        _strokeUnits.Clear();
        _strokeRefused = 0;
    }

    /// <summary>
    /// In: unit indices the pointer passed over, in order (-1 = no unit there). The first unit of the stroke
    /// flips, every later one gets the same value. Turning a unit on is refused when the resulting set
    /// would not fit the tile/metatile capacity; turning off always works.
    /// </summary>
    public void PaintUnits(IEnumerable<int> indices)
    {
        if (!_strokeActive) return;

        var touched = indices.Where(i => i >= 0 && i < IncludedUnits.Count && _strokeUnits.Add(i)).ToList();
        if (touched.Count == 0) return;

        var value = _strokeValue ??= !IncludedUnits[touched[0]];
        var changed = touched.Where(i => IncludedUnits[i] != value).ToList();
        if (changed.Count == 0) return;

        var updated = IncludedUnits.ToList();
        foreach (var i in changed) updated[i] = value;

        if (value && !FitsWithinCapacity(updated))
        {
            // Not all of them fit: take them one by one.
            foreach (var i in changed) updated[i] = false;
            var accepted = 0;
            foreach (var i in changed)
            {
                updated[i] = true;
                if (FitsWithinCapacity(updated)) accepted++;
                else
                {
                    updated[i] = false;
                    _strokeRefused++;
                }
            }
            if (accepted == 0) return;
        }

        IncludedUnits = updated;
    }

    /// <summary>Mouse button released: the full cost line is worked out now, not on every step of the drag.</summary>
    public void EndStroke()
    {
        if (!_strokeActive) return;
        _strokeActive = false;
        UpdateSelectionStatusText();
        if (_strokeRefused > 0) SelectionStatusText += $" {_strokeRefused} not included: no room.";
    }

    /// <summary>True if the ACTUAL tile/metatile usage of exactly the units marked included in <paramref name="candidate"/> fits every applicable cap — recomputed from scratch (not incrementally) so within-atlas dedup between units is always accounted for correctly.</summary>
    private bool FitsWithinCapacity(IReadOnlyList<bool> candidate)
    {
        var rects = ComputeCellRects();

        if (SliceIntoMetatileBlocks && ResolvedGridSize is { } gridSize)
        {
            if (_remainingTileCapacity == int.MaxValue && _remainingMetatileCapacity == int.MaxValue) return true;
            var (tiles, metatiles) = AtlasCapacityPlanner.ComputeMetatileBlockUsage(_sourceRgba32, SourceWidth, rects, gridSize, SkipDuplicateCells, candidate, _signatureSettings, _cache);
            return tiles <= _remainingTileCapacity && metatiles <= _remainingMetatileCapacity;
        }

        if (_remainingTileCapacity == int.MaxValue) return true;
        var used = AtlasCapacityPlanner.ComputePlainSliceUsage(_sourceRgba32, SourceWidth, SourceHeight, rects, SkipDuplicateCells, candidate, _signatureSettings, _cache);
        return used <= _remainingTileCapacity;
    }

    /// <summary>"Select all that fit" — keeps every currently-included unit ON and fills the rest, in order, up to whatever capacity applies (a no-op cap-wise for categories/modes with none, which just turns everything on).</summary>
    public void SelectAllThatFit() => IncludedUnits = ComputeIncludedUnitsPlan(seed: IncludedUnits);

    /// <summary>"Clear selection" — always available, works the same regardless of any capacity (if nothing's selected, Slice &amp; Import simply imports nothing).</summary>
    public void ClearSelection() => IncludedUnits = ComputeCellRects().Select(_ => false).ToList();

    private void RecomputeIncludedUnits() => IncludedUnits = ComputeIncludedUnitsPlan(seed: null);

    private IReadOnlyList<bool> ComputeIncludedUnitsPlan(IReadOnlyList<bool>? seed)
    {
        var rects = ComputeCellRects();

        if (SliceIntoMetatileBlocks && ResolvedGridSize is { } gridSize)
        {
            return _remainingTileCapacity < int.MaxValue || _remainingMetatileCapacity < int.MaxValue
                ? AtlasCapacityPlanner.PlanMetatileBlockSlice(_sourceRgba32, SourceWidth, rects, gridSize,
                    SkipDuplicateCells, _remainingTileCapacity, _remainingMetatileCapacity, seed, _signatureSettings, _cache)
                : rects.Select(_ => true).ToList();
        }

        return _remainingTileCapacity < int.MaxValue
            ? AtlasCapacityPlanner.PlanPlainSlice(_sourceRgba32, SourceWidth, SourceHeight, rects, SkipDuplicateCells, _remainingTileCapacity, seed, _signatureSettings, _cache)
            : rects.Select(_ => true).ToList();
    }

    private void UpdateSelectionStatusText()
    {
        var includedCount = IncludedUnits.Count(u => u);
        var total = IncludedUnits.Count;
        var selected = $"{includedCount}/{total} selected";
        if (_strokeActive)
        {
            SelectionStatusText = selected;
            return;
        }

        if (IsFrameMode)
        {
            var newTiles = FrameBankSlicer.CountNewTiles(_sourceRgba32, SourceWidth, SourceHeight, ComputeCellRects(), FrameColumns, FrameRows,
                SkipDuplicateCells, IncludedUnits, _signatureSettings, _existingFrameTiles);
            SelectionStatusText = $"{selected}, {newTiles} new tile(s), no tile limit in a sub-folder.";
            return;
        }

        // What the selection really costs after duplicates are merged (on Next colours).
        var rects = ComputeCellRects();
        if (SliceIntoMetatileBlocks && ResolvedGridSize is { } gridSize)
        {
            var (tiles, metatiles) = AtlasCapacityPlanner.ComputeMetatileBlockUsage(_sourceRgba32, SourceWidth, rects, gridSize, SkipDuplicateCells, IncludedUnits, _signatureSettings, _cache);
            SelectionStatusText = $"{selected}. {CostText("Tiles", tiles, _remainingTileCapacity)} {CostText("Metatiles", metatiles, _remainingMetatileCapacity)}";
        }
        else
        {
            var tiles = AtlasCapacityPlanner.ComputePlainSliceUsage(_sourceRgba32, SourceWidth, SourceHeight, rects, SkipDuplicateCells, IncludedUnits, _signatureSettings, _cache);
            SelectionStatusText = $"{selected}. {CostText("Tiles", tiles, _remainingTileCapacity)}";
        }
    }

    /// <summary>In: new items the selection adds, free slots before it (int.MaxValue = no limit). Out: "Tiles: 4 new, 54 free after import."</summary>
    private static string CostText(string what, int added, int freeNow) =>
        freeNow == int.MaxValue ? $"{what}: {added} new." : $"{what}: {added} new, {Math.Max(0, freeNow - added)} free after import.";

    public AtlasSliceParameters BuildParameters() => new()
    {
        CellWidth = CellWidth,
        CellHeight = CellHeight,
        OffsetLeft = OffsetLeft,
        OffsetTop = OffsetTop,
        Spacing = Spacing,
        PadIncompleteEdgeCells = PadIncompleteEdgeCells
    };

    public IReadOnlyList<PixelRect> ComputeCellRects() => BuildParameters().ComputeCellRects(SourceWidth, SourceHeight);

    private void RecomputeCellCount()
    {
        _cache.ClearKeys();
        var rects = ComputeCellRects();
        CellCount = rects.Count;
        CanOfferTransparentTileFirst = !_categoryHasReservedBlankConcept && !_categoryAlreadyHasTransparentTile &&
            TransparentTileDetector.AnyCellFullyTransparent(_sourceRgba32, SourceWidth, rects);
        RecomputeIncludedUnits();
    }
}
