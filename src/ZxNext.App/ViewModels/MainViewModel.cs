using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZxNext.App.Rendering;
using ZxNext.App.Views;
using ZxNext.Core.AtlasSlicer;
using ZxNext.Core.Conversion;
using ZxNext.Core.Editing;
using ZxNext.Core.Export;
using ZxNext.Core.Imaging;
using ZxNext.Core.Model;
using ZxNext.Core.PaletteAllocation;
using ZxNext.Core.Project;
using ZxNext.Core.Quantization;
using ZxNext.Core.Settings;

namespace ZxNext.App.ViewModels;

public record ImportOutcome(bool Success, ImportFailureReason Reason, AssetCategory Category, string? Error);

/// <summary>
/// Composition root view model: owns the project state, the tree, the source-images library,
/// and the three right-pane panels; orchestrates drag-drop conversion, selection, and project
/// save/load/recent-list management.
/// </summary>
public partial class MainViewModel : ObservableObject
{
    private ProjectState _project = new();

    /// <summary>Read-only access to the live project state for windows (Metatile/Map Editor) that need broad read/write access beyond what a narrow callback could reasonably capture — mirrors how Core services (MetatileService, etc.) already take ProjectState directly rather than individual fields.</summary>
    public ProjectState Project => _project;

    private readonly IImageDecoder _decoder;
    private GraphicsAsset? _selectedAsset;
    private readonly Stack<Action> _undoStack = new();
    private readonly Dictionary<(int X, int Y), int> _strokeOriginalIndices = new();
    private GraphicsAsset? _strokeAsset;

    public ProjectTreeViewModel Tree { get; }
    public SourceImagesPanelViewModel SourceImages { get; }
    public ImageViewerViewModel ImageViewer { get; }
    public PaletteStripViewModel PaletteStrip { get; }
    public PixelEditorViewModel PixelEditor { get; }

    public ObservableCollection<string> RecentProjects { get; } = [];

    [ObservableProperty]
    private string? currentProjectPath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitle))]
    private string projectTitle = "Untitled";

    /// <summary>True whenever the in-memory project has changes not yet written to disk — nothing autosaves, so this drives the title-bar "*" and the discard-confirmation prompts.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitle))]
    private bool hasUnsavedChanges;

    public string WindowTitle => $"ZxNext Studio — {ProjectTitle}{(HasUnsavedChanges ? " *" : "")}";

    /// <summary>Raised (handled by code-behind, which owns dialog ownership) when the user wants to re-quantize the currently selected tile/sprite.</summary>
    public event Action<Guid, DitherMode, StretchMode, AssetCategory>? ReQuantizeRequested;

    /// <summary>Raised (handled by code-behind, which owns window ownership) when the user asks for Help — F1 or the Help menu.</summary>
    public event Action? HelpRequested;

    /// <summary>
    /// Raised right after a project finishes loading (Open, Open Recent, or the startup auto-reopen) if
    /// it's a legacy .zxngc saved before <see cref="ProjectState.MetatileGridSize"/> was asked up front in
    /// the New Project dialog and still has no value. Code-behind owns window ownership, so it shows the
    /// picker (once, here, instead of lazily at the first place that used to need it — Metatile Editor,
    /// New Map, Atlas Slicer's metatile-block checkbox).
    /// </summary>
    public event Action? MetatileGridSizeNeeded;

    [RelayCommand]
    private void ShowHelp() => HelpRequested?.Invoke();

    public MainViewModel(
        ProjectTreeViewModel tree,
        SourceImagesPanelViewModel sourceImages,
        ImageViewerViewModel imageViewer,
        PaletteStripViewModel paletteStrip,
        PixelEditorViewModel pixelEditor,
        IImageDecoder decoder)
    {
        Tree = tree;
        SourceImages = sourceImages;
        ImageViewer = imageViewer;
        PaletteStrip = paletteStrip;
        PixelEditor = pixelEditor;
        _decoder = decoder;

        Tree.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ProjectTreeViewModel.SelectedNode))
            {
                OnSelectionChanged();
            }
        };

        SourceImages.SourceImageAdded += source => _project.SourceImages.Add(source);
        SourceImages.DeleteImageRequested += DeleteSourceImage;
        SourceImages.ReloadImageRequested += async id => await ReloadSourceImageAsync(id);
        SourceImages.ReplaceImageRequested += async id => await ReplaceSourceImageAsync(id);
        // The previewed source image was removed: show the selected asset again.
        SourceImages.Images.CollectionChanged += (_, _) =>
        {
            if (_previewedSourceId is { } id && SourceImages.Images.All(i => i.Model.Id != id)) RestoreAssetPreview();
        };
        PaletteStrip.OptimizeBankRequested += async () => await OptimizeCurrentBankAsync();

        RefreshRecentProjects();
    }

    /// <summary>A busy-indicator status update: <paramref name="Current"/>/<paramref name="Total"/> (both set, Total > 0) draws a real filling percentage; either omitted keeps the indeterminate marquee — used for single Core calls with no countable sub-steps (e.g. a plain project save).</summary>
    private readonly record struct BusyProgress(string Message, int? Current = null, int? Total = null);

    /// <summary>
    /// Shows a non-closable "please wait" indicator (owner window disabled) for the duration of
    /// <paramref name="work"/>, so any operation slow enough to matter — project load/save, bulk
    /// re-quantize, atlas slicing, export — never just freezes the UI with no feedback. The heavy
    /// part of <paramref name="work"/> should run via <c>Task.Run</c> so the UI thread stays free to
    /// keep the indicator animating and pump <paramref name="work"/>'s progress reports; anything
    /// that touches WPF-bound collections (the tree, source images list) must happen back on the
    /// UI thread, i.e. after an awaited <c>Task.Run</c> call, never inside it.
    /// </summary>
    private static async Task RunBusyAsync(string initialMessage, Func<IProgress<BusyProgress>, Task> work)
    {
        var owner = Application.Current.MainWindow;
        var busy = new BusyWindow { Owner = owner, Message = initialMessage };
        if (owner is not null) owner.IsEnabled = false;
        busy.Show();

        try
        {
            var progress = new Progress<BusyProgress>(p =>
            {
                busy.Message = p.Message;
                busy.SetProgress(p.Current, p.Total);
            });
            await work(progress);
        }
        finally
        {
            busy.AllowCloseAndClose();
            if (owner is not null) owner.IsEnabled = true;
        }
    }

    /// <summary>Decodes a source image's pixels — used both to import directly and to feed the atlas slicer preview.</summary>
    public DecodedImage DecodeSource(SourceImageViewModel source) => _decoder.Decode(source.Model.FilePath);

    /// <summary>
    /// Core (ReservedBlankAssetService) has no UI dependency, so when it silently auto-creates a
    /// category's reserved blank tile as a side effect of some OTHER operation — a plain import, an
    /// Atlas Slicer batch, or (via EnsureBlankMetatile) creating the first metatile or map of a given
    /// Kind+GridSize — nothing ever calls Tree.AddAssetNode for it. Without this, the tile exists in
    /// ProjectState.Assets (correct for export/save) but has no tree node at all until the next full
    /// project load, which rebuilds the tree from every asset (see the Load handler's own loop) — a real
    /// gap this call plugs by adding any missing node (always at the front, matching where the reserved
    /// blank's SortIndex already puts it for export). Cheap, safe to call after any operation that MIGHT
    /// have created one, even when it didn't — every already-present node is skipped as a no-op.
    /// </summary>
    public void SyncReservedBlankAssetNodes()
    {
        foreach (var asset in _project.Assets.Where(a => a.IsReservedBlank))
        {
            if (Tree.FindLeafNode(asset.Id) is null) Tree.AddAssetNode(asset, _project, insertAtFront: true);
        }
    }

    /// <summary>In: tiles the Map Editor added (sets from a picture) and removed (replaced metatiles). Brings the tree up to date; tile palettes may have moved, so undo is cleared.</summary>
    public void SyncMapEditorTiles(IReadOnlyList<GraphicsAsset> added, IReadOnlyList<Guid> removed)
    {
        if (added.Count == 0 && removed.Count == 0) return;
        foreach (var id in removed) Tree.RemoveAssetNode(id, _project);
        Tree.AddAssetNodes(added.Where(t => _project.Assets.Contains(t)).ToList(), _project);
        Tree.ClearMultiSelection();
        _undoStack.Clear();
        OnSelectionChanged();
    }

    /// <summary>
    /// Removes the tree nodes for assets deleted from OUTSIDE the main tree — currently only the Metatile
    /// Editor's GridSize=1 "deleting a metatile really means deleting its one tile" path (see
    /// MetatileEditorViewModel.DeletedTileAssetIds), which has no Project Tree of its own to update
    /// directly. Mirrors Tree.RemoveAssetNode's own use in this class's ordinary asset-delete flow; safe to
    /// call with an empty list (every real deletion path already synced itself before this exists).
    /// </summary>
    public void SyncDeletedAssetNodes(IReadOnlyList<Guid> deletedAssetIds)
    {
        foreach (var id in deletedAssetIds) Tree.RemoveAssetNode(id, _project);
    }

    /// <summary>
    /// Re-reads the names of assets renamed from OUTSIDE the main tree — currently only the Metatile Editor's
    /// GridSize=1 "renaming a metatile also renames its one tile" path (see
    /// MetatileEditorViewModel.RenamedTileAssetIds), which has no Project Tree of its own. Same shape as
    /// <see cref="SyncDeletedAssetNodes"/>: the rename itself already happened on the asset, this only
    /// catches up the tree row (and the image viewer's header, if that asset is the one on screen). An id
    /// whose asset is gone by now (renamed, then deleted in the same editor session) is simply skipped.
    /// </summary>
    public void SyncRenamedAssetNodes(IReadOnlyList<Guid> renamedAssetIds)
    {
        foreach (var id in renamedAssetIds)
        {
            if (_project.Assets.FirstOrDefault(a => a.Id == id) is not { } asset) continue;
            if (Tree.FindLeafNode(id) is { } node) node.Name = asset.Name;
            if (_selectedAsset?.Id == id) ImageViewer.SelectedAssetName = asset.Name;
        }
    }

    /// <summary>In: decoded full source. Out: the stretch for new imports, from the Settings default.</summary>
    private static LevelStretch DefaultStretchFor(DecodedImage decoded) =>
        LevelStretch.Measure(decoded.Rgba32, AppSettingsStore.Load().DefaultStretchMode ?? StretchMode.Off);

    /// <summary>Called by the tree view when a source image dropped onto a category folder (or 8bpp sub-folder) already matches the target cell size exactly.</summary>
    public ImportOutcome ImportIntoCategory(SourceImageViewModel source, AssetCategory category, string folderPath, int? maxColors = null)
    {
        var decoded = DecodeSource(source);
        var result = AssetImporter.Import(_project, source.Model, decoded.Rgba32, category, folderPath, AppSettingsStore.Load().DefaultDitherMode ?? DitherMode.None, maxColors,
            stretch: DefaultStretchFor(decoded));

        if (result.Success)
        {
            Tree.AddAssetNode(result.Asset!, _project);
            HasUnsavedChanges = true;
            OnSelectionChanged(); // re-derive whatever the palette panel is currently showing — the newly imported tile may have added colours to a bank slot/folder palette it's displaying; called BEFORE the status text below since OnSelectionChanged sets its own (see OptimizeCurrentBankAsync's own ordering note)
            PixelEditor.StatusText = $"Imported {result.Asset!.Name} into {folderPath} ({category}).";
        }
        else if (result.Reason == ImportFailureReason.RedundantWithReservedBlank)
        {
            PixelEditor.StatusText = result.Error ?? ""; // not a real failure — friendly "already covered" message
        }
        else
        {
            PixelEditor.StatusText = $"Import failed: {result.Error}";
        }

        SyncReservedBlankAssetNodes();
        return new ImportOutcome(result.Success, result.Reason, category, result.Error);
    }

    /// <summary>
    /// Called after the user confirms the Layer2 placement dialog — <paramref name="placedRgba32"/>
    /// is already cropped/padded to its final <paramref name="width"/>x<paramref name="height"/> by
    /// <see cref="Layer2PlacementViewModel.BuildPlacedRgba"/>. <paramref name="offsetX"/>/
    /// <paramref name="offsetY"/>/<paramref name="cropWidth"/>/<paramref name="cropHeight"/> record
    /// EXACTLY what was read from the source (which can be smaller than width/height when padded)
    /// so a later re-quantize can reproduce this same composition instead of over-reading past the
    /// source's actual bounds. <paramref name="maxColors"/> matters most for Layer2_640x256x4 (only
    /// 15 usable colours) — real art almost always needs reducing to fit.
    /// </summary>
    public ImportOutcome ImportLayer2Placement(
        SourceImageViewModel source, AssetCategory category, string folderPath, byte[] placedRgba32, int width, int height,
        int offsetX, int offsetY, int cropWidth, int cropHeight, int? maxColors = null)
    {
        var placedSource = new SourceImage
        {
            Id = source.Model.Id,
            FileName = source.Model.FileName,
            FilePath = source.Model.FilePath,
            Width = width,
            Height = height
        };
        var result = AssetImporter.Import(_project, placedSource, placedRgba32, category, folderPath, AppSettingsStore.Load().DefaultDitherMode ?? DitherMode.None, maxColors,
            sourceOffsetX: offsetX, sourceOffsetY: offsetY, sourceCropWidth: cropWidth, sourceCropHeight: cropHeight,
            stretch: DefaultStretchFor(DecodeSource(source)));

        if (result.Success)
        {
            Tree.AddAssetNode(result.Asset!, _project);
            HasUnsavedChanges = true;
            OnSelectionChanged(); // re-derive whatever the palette panel is currently showing — see the analogous note in ImportIntoCategory
            PixelEditor.StatusText = $"Imported {result.Asset!.Name} into {folderPath} ({category}), {width}x{height}.";
        }
        else
        {
            PixelEditor.StatusText = $"Import failed: {result.Error}";
        }

        return new ImportOutcome(result.Success, result.Reason, category, result.Error);
    }

    /// <summary>Called after the user confirms the atlas slicer dialog for an oversized dropped sprite-sheet/tile-sheet image — can be thousands of cells, so it runs off the UI thread behind a busy indicator. Not used for Layer2 categories, which go through <see cref="ImportLayer2Placement"/> instead (exactly one output image, never a repeating grid).</summary>
    public async Task ImportSlicedAsync(SourceImageViewModel source, AssetCategory category, string folderPath, AtlasSliceParameters parameters,
        bool skipDuplicateCells, bool placeTransparentTileFirst = false, IReadOnlyList<bool>? includedUnits = null)
    {
        var decoded = DecodeSource(source);
        var rects = parameters.ComputeCellRects(decoded.Width, decoded.Height);
        var ditherMode = AppSettingsStore.Load().DefaultDitherMode ?? DitherMode.None; // read once, not per cell — this loop can run thousands of times
        var stretch = DefaultStretchFor(decoded); // whole source, once

        await RunBusyAsync($"Slicing {source.Model.FileName}...", async progress =>
        {
            // Tiles the folder already has count as seen.
            var seenCellContent = new HashSet<string>(skipDuplicateCells ? ExistingTileIndex.Build(_project, category, folderPath, null).Tiles.Keys : []);
            var imported = new List<GraphicsAsset>();
            var failed = 0;
            var duplicatesSkipped = 0;
            var excludedBySelection = 0;
            var reportStep = Math.Max(1, rects.Count / 100);

            await Task.Run(() =>
            {
                for (var i = 0; i < rects.Count; i++)
                {
                    var rect = rects[i];
                    if (i % reportStep == 0 || i == rects.Count - 1)
                    {
                        progress.Report(new BusyProgress($"Slicing {source.Model.FileName}: cell {i + 1}/{rects.Count}...", i + 1, rects.Count));
                    }

                    if (includedUnits is not null && i < includedUnits.Count && !includedUnits[i])
                    {
                        excludedBySelection++;
                        continue;
                    }

                    var cellRgba = PixelRectExtractor.ExtractPadded(decoded.Rgba32, decoded.Width, decoded.Height, rect);

                    if (skipDuplicateCells)
                    {
                        var signature = CellSignature.Of(cellRgba, rect.Width, rect.Height, new CellSignatureSettings(ditherMode, stretch)); // after Next conversion, same as the slicer dialog
                        if (!seenCellContent.Add(signature))
                        {
                            duplicatesSkipped++;
                            continue;
                        }
                    }

                    var cellSource = new SourceImage
                    {
                        Id = source.Model.Id,
                        FileName = $"{source.Model.FileName}_{rect.X}_{rect.Y}",
                        FilePath = source.Model.FilePath,
                        Width = rect.Width,
                        Height = rect.Height
                    };

                    var result = AssetImporter.Import(_project, cellSource, cellRgba, category, folderPath, ditherMode, null, rect.X, rect.Y, stretch: stretch);
                    if (result.Success) imported.Add(result.Asset!);
                    else if (result.Reason == ImportFailureReason.RedundantWithReservedBlank) duplicatesSkipped++; // pixel-identical to the reserved blank tile — same bucket as a same-batch duplicate
                    else failed++;
                }
            });

            var movedTransparentToFront = false;
            Guid? transparentAssetId = null;
            if (placeTransparentTileFirst)
            {
                // Only the FIRST fully-transparent import (there could be several identical ones if
                // duplicate-skipping is off) needs moving — the rest, if any, just stay wherever they
                // landed; there's nothing meaningfully "more correct" about moving every one of them.
                var transparentAsset = imported.FirstOrDefault(a => TransparentTileDetector.IsAssetFullyTransparent(_project, a));
                if (transparentAsset is not null)
                {
                    // SortIndex only needs to be LOWER than every sibling in this category for
                    // AssetExportIndexer's OrderBy-based ranking to put it first — it doesn't need to be
                    // dense or non-negative (see NextSortIndex, which only ever reads the Max()).
                    var siblingIndices = _project.Assets.Where(a => a.Category == category && a.Id != transparentAsset.Id).Select(a => a.SortIndex).ToList();
                    transparentAsset.SortIndex = (siblingIndices.Count > 0 ? siblingIndices.Min() : 0) - 1;
                    movedTransparentToFront = true;
                    transparentAssetId = transparentAsset.Id;
                }
            }

            // The tree's display order is plain insertion order, not SortIndex (see AddAssetNode's own
            // doc comment) — the transparent asset needs to go in at the front of its folder explicitly,
            // or the SortIndex change above would be invisible in the tree despite being real for export.
            Tree.AddAssetNodes(imported, _project, atFrontId: transparentAssetId);
            SyncReservedBlankAssetNodes(); // the category's reserved blank tile may have been auto-created mid-slice (first cell in) and never got a node of its own above

            if (imported.Count > 0) HasUnsavedChanges = true;
            OnSelectionChanged(); // re-derive whatever the palette panel is currently showing — see the analogous note in ImportIntoCategory; harmless no-op when nothing was imported

            var message = $"Sliced {source.Model.FileName}: {imported.Count} cell(s) imported into {folderPath}.";
            if (movedTransparentToFront) message += " Transparent tile placed first.";
            if (duplicatesSkipped > 0) message += $" {duplicatesSkipped} duplicate(s) skipped.";
            if (excludedBySelection > 0) message += $" {excludedBySelection} cell(s) excluded by selection.";
            if (failed > 0) message += $" {failed} failed (likely palette overflow — try Re-quantize category from the overflow dialog on a single-tile import, or reduce colours before slicing).";
            PixelEditor.StatusText = message;
        });
    }

    /// <summary>Slices an atlas into a Tile4Bpp sub-folder, one unit = one animation frame. See <see cref="FrameBankSlicer"/>.</summary>
    public async Task ImportSlicedAsFramesAsync(SourceImageViewModel source, string folderPath, AtlasSliceParameters frameParameters,
        int columns, int rows, bool skipDuplicates, IReadOnlyList<bool>? includedFrames)
    {
        var decoded = DecodeSource(source);
        var frames = frameParameters.ComputeCellRects(decoded.Width, decoded.Height);
        var settings = new CellSignatureSettings(AppSettingsStore.Load().DefaultDitherMode ?? DitherMode.None, DefaultStretchFor(decoded));

        await RunBusyAsync($"Slicing {source.Model.FileName} into frames...", async progress =>
        {
            var reportStep = Math.Max(1, frames.Count / 100);
            var result = await Task.Run(() => FrameBankSlicer.Slice(_project, source.Model, decoded.Rgba32, decoded.Width, decoded.Height, folderPath,
                frames, columns, rows, skipDuplicates, includedFrames, settings, f =>
                {
                    if (f % reportStep == 0) progress.Report(new BusyProgress($"Slicing {source.Model.FileName}: frame {f + 1}/{frames.Count}...", f + 1, frames.Count));
                }));

            Tree.AddAssetNodes(result.Imported, _project);
            SyncReservedBlankAssetNodes();
            if (result.Frames > 0) HasUnsavedChanges = true;
            OnSelectionChanged();

            var message = $"Sliced {source.Model.FileName}: {result.Frames} frame(s) of {columns}x{rows}, {result.Imported.Count} new tile(s) in {folderPath}.";
            if (result.DuplicatesSkipped > 0) message += $" {result.DuplicatesSkipped} duplicate(s) skipped.";
            if (result.ExcludedFrames > 0) message += $" {result.ExcludedFrames} frame(s) excluded by selection.";
            if (result.MovedTiles > 0) message += $" {result.MovedTiles} existing tile(s) moved to a palette with room.";
            if (result.FailedFrames > 0) message += $" {result.FailedFrames} frame(s) failed: {result.FirstError}";
            PixelEditor.StatusText = message;
        });
    }

    /// <summary>
    /// Slices an atlas into gridSize*gridSize-tile blocks (e.g. 16x16 for gridSize=2) for Tile4Bpp/Tile8Bpp
    /// only — each block is split into its 8x8 tiles (<see cref="AtlasSliceParameters.ComputeSubCellRects"/>),
    /// every tile imported exactly like <see cref="ImportSlicedAsync"/> does, and a <see cref="Metatile"/> is
    /// auto-built from the resulting tile ids and added to the project's metatile library. Duplicate tiles
    /// and metatiles are looked for in this slice and among those already in the folder, by final Next
    /// colours, so a match holds whatever palette the existing tile uses (see <see cref="ExistingTileIndex"/>). If any sub-tile of a
    /// block fails to import (palette overflow etc.), the whole block is skipped — no partially-built
    /// metatile with a missing cell is ever created.
    /// </summary>
    public async Task ImportSlicedAsMetatilesAsync(SourceImageViewModel source, AssetCategory category, string folderPath,
        AtlasSliceParameters blockParameters, int gridSize, bool skipDuplicateCells, IReadOnlyList<bool>? includedUnits = null)
    {
        var decoded = DecodeSource(source);
        var blocks = blockParameters.ComputeCellRects(decoded.Width, decoded.Height);
        var kind = category == AssetCategory.Tile4Bpp ? MetatileKind.FourBpp : MetatileKind.EightBpp;
        var ditherMode = AppSettingsStore.Load().DefaultDitherMode ?? DitherMode.None; // read once, not per tile — this loop can run thousands of times
        var stretch = DefaultStretchFor(decoded); // whole source, once

        await RunBusyAsync($"Slicing {source.Model.FileName} into metatiles...", async progress =>
        {
            var newlyImported = new List<GraphicsAsset>();
            var metatilesCreated = 0;
            var metatilesReused = 0;
            var duplicateMetatilesSkipped = 0;
            var tilesReused = 0;
            var blocksFailed = 0;
            var blocksExcludedBySelection = 0;
            var reportStep = Math.Max(1, blocks.Count / 100);
            var blankTileId = ReservedBlankAssetService.EnsureBlankTile(_project, category).Id;
            var existing = skipDuplicateCells ? ExistingTileIndex.Build(_project, category, folderPath, gridSize) : null;
            var seenTileSignatures = new Dictionary<string, Guid>(existing?.Tiles ?? new Dictionary<string, Guid>());
            var seenMetatileSignatures = new HashSet<string>(existing?.Metatiles.Keys ?? []);

            await Task.Run(() =>
            {
                for (var b = 0; b < blocks.Count; b++)
                {
                    var block = blocks[b];
                    if (b % reportStep == 0 || b == blocks.Count - 1)
                    {
                        progress.Report(new BusyProgress($"Slicing {source.Model.FileName}: block {b + 1}/{blocks.Count}...", b + 1, blocks.Count));
                    }

                    if (includedUnits is not null && b < includedUnits.Count && !includedUnits[b])
                    {
                        blocksExcludedBySelection++;
                        continue;
                    }

                    var subRects = AtlasSliceParameters.ComputeSubCellRects(block, gridSize);
                    var cells = new List<MetatileCell>(subRects.Count);
                    var cellKeys = new List<string?>(subRects.Count);
                    var blockOk = true;

                    foreach (var subRect in subRects)
                    {
                        var subRgba = PixelRectExtractor.Extract(decoded.Rgba32, decoded.Width, subRect);
                        var signature = skipDuplicateCells ? CellSignature.Of(subRgba, subRect.Width, subRect.Height, new CellSignatureSettings(ditherMode, stretch)) : null; // after Next conversion

                        if (signature is not null && seenTileSignatures.TryGetValue(signature, out var existingId))
                        {
                            tilesReused++;
                            cells.Add(new MetatileCell { TileAssetId = existingId });
                            cellKeys.Add(existingId == blankTileId ? null : signature);
                            continue;
                        }

                        var subSource = new SourceImage
                        {
                            Id = source.Model.Id,
                            FileName = $"{source.Model.FileName}_{subRect.X}_{subRect.Y}",
                            FilePath = source.Model.FilePath,
                            Width = subRect.Width,
                            Height = subRect.Height
                        };

                        var result = AssetImporter.Import(_project, subSource, subRgba, category, folderPath, ditherMode, null, subRect.X, subRect.Y, stretch: stretch);
                        Guid tileId;
                        if (result.Success)
                        {
                            newlyImported.Add(result.Asset!);
                            tileId = result.Asset!.Id;
                        }
                        else if (result.Reason == ImportFailureReason.RedundantWithReservedBlank)
                        {
                            tileId = ReservedBlankAssetService.EnsureBlankTile(_project, category).Id;
                            tilesReused++;
                        }
                        else
                        {
                            blockOk = false;
                            break;
                        }

                        if (signature is not null) seenTileSignatures[signature] = tileId;
                        cells.Add(new MetatileCell { TileAssetId = tileId });
                        cellKeys.Add(tileId == blankTileId ? null : signature);
                    }

                    if (!blockOk)
                    {
                        blocksFailed++;
                        continue;
                    }

                    // A block whose every cell resolved to the reserved blank tile is, by definition, pixel-
                    // identical to the Kind+GridSize's own reserved blank metatile — reuse that single
                    // canonical metatile instead of creating another functionally-identical one that would
                    // just eat into the 255-per-Kind cap for nothing (see AtlasCapacityPlanner, which already
                    // treats an all-transparent block as free for exactly this reason).
                    if (cells.All(c => c.TileAssetId == blankTileId))
                    {
                        ReservedBlankAssetService.EnsureBlankMetatile(_project, kind, gridSize);
                        metatilesReused++;
                        continue;
                    }

                    // Whole-block dedup: a block that looks like a metatile of this slice, or one the project
                    // already has, reuses it instead of eating into the per-Kind cap.
                    var metatileSignature = skipDuplicateCells ? AtlasSliceCache.MetatileKey(cellKeys) : null;
                    if (metatileSignature is not null && seenMetatileSignatures.Contains(metatileSignature))
                    {
                        duplicateMetatilesSkipped++;
                        continue;
                    }

                    var autoName = $"{source.Model.FileName}_{block.X}_{block.Y}";
                    var metatileResult = MetatileService.Create(_project, autoName, kind, gridSize, cells);
                    if (metatileResult.Success)
                    {
                        metatilesCreated++;
                        if (metatileSignature is not null) seenMetatileSignatures.Add(metatileSignature);
                    }
                    else blocksFailed++;
                }
            });

            Tree.AddAssetNodes(newlyImported, _project);
            SyncReservedBlankAssetNodes();

            if (newlyImported.Count > 0 || metatilesCreated > 0) HasUnsavedChanges = true;
            OnSelectionChanged(); // re-derive whatever the palette panel is currently showing — see the analogous note in ImportIntoCategory; harmless no-op when nothing was imported

            var message = $"Sliced {source.Model.FileName}: {metatilesCreated} metatile(s) created, {newlyImported.Count} tile(s) imported, {tilesReused} tile(s) reused.";
            if (metatilesReused > 0) message += $" {metatilesReused} fully-blank block(s) reused the existing Blank metatile instead of creating new ones.";
            if (duplicateMetatilesSkipped > 0) message += $" {duplicateMetatilesSkipped} block(s) matched a metatile of this slice or of the project and reused it.";
            if (blocksExcludedBySelection > 0) message += $" {blocksExcludedBySelection} block(s) excluded by selection.";
            if (blocksFailed > 0) message += $" {blocksFailed} block(s) skipped (likely palette overflow — reduce colours before slicing).";
            PixelEditor.StatusText = message;
        });
    }

    /// <summary>
    /// Re-crops an asset's own source region, correctly reproducing a Layer2 placement's padding
    /// (a padded canvas is bigger than what was actually read from the source — naively re-cropping
    /// a canvas-sized rectangle would run off the end of the source) as well as an ordinary tile's
    /// exact-size crop.
    /// </summary>
    private static byte[] BuildCellRgba(DecodedImage decoded, GraphicsAsset asset)
    {
        if (asset.Category.IsLayer2())
        {
            return Layer2Composer.Compose(decoded.Rgba32, decoded.Width, decoded.Height,
                asset.SourceOffsetX, asset.SourceOffsetY, asset.SourceCropWidth, asset.SourceCropHeight,
                asset.Width, asset.Height);
        }

        var rect = new PixelRect(asset.SourceOffsetX, asset.SourceOffsetY, asset.Width, asset.Height);
        return TileTurn.Apply(PixelRectExtractor.Extract(decoded.Rgba32, decoded.Width, rect), 4, asset.SourceTurn);
    }

    /// <summary>Re-converts one already-placed tile/sprite from its original source region (tracked via SourceOffsetX/Y), replacing its pixels/palette assignment in place.</summary>
    public ImportOutcome ReQuantizeAsset(Guid assetId, DitherMode newDitherMode, StretchMode newStretchMode, int? maxFourBppColors, DecodedImage? preDecoded = null)
    {
        var asset = _project.Assets.FirstOrDefault(a => a.Id == assetId);
        if (asset is null) return new ImportOutcome(false, ImportFailureReason.None, default, "Asset no longer exists.");

        if (asset.SourceImageId is not { } sourceId ||
            _project.SourceImages.FirstOrDefault(s => s.Id == sourceId) is not { } source)
        {
            PixelEditor.StatusText = "Can't re-quantize: source image is no longer in the project.";
            return new ImportOutcome(false, ImportFailureReason.None, asset.Category, "Source image missing.");
        }

        var decoded = preDecoded ?? _decoder.Decode(source.FilePath);
        var cellRgba = BuildCellRgba(decoded, asset);
        var cellSource = new SourceImage { Id = source.Id, FileName = asset.Name, FilePath = source.FilePath, Width = asset.Width, Height = asset.Height };

        var originalName = asset.Name;

        var result = _project.ReplaceFlatPaletteAsset(asset, () =>
            AssetImporter.Import(_project, cellSource, cellRgba, asset.Category, asset.FolderPath, newDitherMode, maxFourBppColors, asset.SourceOffsetX, asset.SourceOffsetY, replacingAssetId: asset.Id,
                sourceCropWidth: asset.SourceCropWidth, sourceCropHeight: asset.SourceCropHeight, priority: asset.IsPriority,
                stretch: LevelStretch.Measure(decoded.Rgba32, newStretchMode)));
        if (!result.Success)
        {
            PixelEditor.StatusText = $"Re-quantize failed: {result.Error}";
            return new ImportOutcome(false, result.Reason, asset.Category, result.Error);
        }

        result.Asset!.Name = originalName;
        result.Asset.SortIndex = asset.SortIndex; // re-quantize replaces the asset object; keep its original export/tile-index position
        result.Asset.IsLocked = asset.IsLocked;   // ...and its lock state — re-quantizing a locked asset must not silently unlock it
        result.Asset.IsMapRepresentative = asset.IsMapRepresentative; // ...and whether it's its sub-folder's map icon
        result.Asset.SourceTurn = asset.SourceTurn;
        // IsPriority is already set by the import above (priority: asset.IsPriority), which also allocated the priority colour twins.
        Tree.ReplaceAssetNode(asset.Id, result.Asset, _project); // keeps its position in the list instead of jumping to the bottom

        if (asset.Category.UsesPaletteBank())
        {
            // The re-quantized asset may have landed in a different (or brand-new) slot, leaving its
            // OLD slot with nothing left using it — drop any such now-orphaned slot so the bank never
            // silently accumulates dead palettes nobody references.
            _project.CompactPaletteBank(asset.Category);
        }
        else
        {
            // ReplaceFlatPaletteAsset may have remapped every OTHER asset sharing this folder's flat
            // palette too (not just this one) — refresh whatever's currently shown, and drop any
            // pending undo entry, since it could reference now-stale pixel indices.
            _undoStack.Clear();
            OnSelectionChanged();
        }

        HasUnsavedChanges = true;
        PixelEditor.StatusText = $"Re-quantized {originalName} (dither: {newDitherMode}, stretch: {newStretchMode}).";
        return new ImportOutcome(true, ImportFailureReason.None, asset.Category, null);
    }

    /// <summary>
    /// "Replace image...": gives one existing tile/sprite/Layer2 asset a NEW picture, taken from
    /// <paramref name="newSourceImageId"/> at <paramref name="offsetX"/>/<paramref name="offsetY"/>, while
    /// the asset itself stays the same asset: same id, name, export index (SortIndex), lock, folder and
    /// tree position, so every metatile cell, map placement and animation target that uses it keeps
    /// working and no hardcoded index in the user's own game code moves. Mechanically this IS
    /// <see cref="ReQuantizeAsset"/> pointed at a different source region, which is why both go through
    /// <see cref="ProjectState.ReplaceFlatPaletteAsset"/> (all-or-nothing palette handling) and
    /// <c>replacingAssetId</c> (identity kept, see <see cref="AssetImporter.Import"/>).
    ///
    /// <para>
    /// The asset's live source link moves to the new source image, since that is what a later re-quantize
    /// or dither change must read. The old source image is therefore left with one fewer asset made from
    /// it, and once nothing is made from it at all, deleting it in the Source Images panel is a plain
    /// one-question delete with no cascade (see <see cref="DeleteSourceImage"/>).
    /// </para>
    ///
    /// <para>
    /// <paramref name="copyWidth"/>/<paramref name="copyHeight"/> are how many real source pixels get
    /// read, which equals the asset's size for a tile/sprite but can be less for a Layer2 image placed
    /// from a source smaller than the canvas (the rest stays transparent) — stored on the asset so a later
    /// re-quantize reproduces this same composition instead of over-reading past the source, exactly as
    /// the Layer2 import path already does.
    /// </para>
    /// </summary>
    public ImportOutcome ReplaceAssetImage(Guid assetId, Guid newSourceImageId, int offsetX, int offsetY, int copyWidth, int copyHeight, int? maxColors = null)
    {
        var asset = _project.Assets.FirstOrDefault(a => a.Id == assetId);
        if (asset is null) return new ImportOutcome(false, ImportFailureReason.None, default, "Asset no longer exists.");

        if (_project.SourceImages.FirstOrDefault(s => s.Id == newSourceImageId) is not { } source)
        {
            PixelEditor.StatusText = "Can't replace the image: that source image is no longer in the project.";
            return new ImportOutcome(false, ImportFailureReason.None, asset.Category, "Source image missing.");
        }

        var decoded = _decoder.Decode(source.FilePath);
        byte[] cellRgba;
        if (asset.Category.IsLayer2())
        {
            cellRgba = Layer2Composer.Compose(decoded.Rgba32, decoded.Width, decoded.Height,
                offsetX, offsetY, copyWidth, copyHeight, asset.Width, asset.Height);
        }
        else
        {
            // A tile/sprite reads its exact size, so the region has to be fully inside the image — the
            // dialog already snaps and clamps it, this is the guard for anything else calling in.
            if (offsetX < 0 || offsetY < 0 || offsetX + asset.Width > decoded.Width || offsetY + asset.Height > decoded.Height)
            {
                PixelEditor.StatusText = $"Can't replace the image: that {asset.Width}x{asset.Height} region doesn't fit inside \"{source.FileName}\".";
                return new ImportOutcome(false, ImportFailureReason.None, asset.Category, "Region outside the image.");
            }
            cellRgba = PixelRectExtractor.Extract(decoded.Rgba32, decoded.Width, new PixelRect(offsetX, offsetY, asset.Width, asset.Height));
        }

        var originalName = asset.Name;
        var cellSource = new SourceImage { Id = source.Id, FileName = asset.Name, FilePath = source.FilePath, Width = asset.Width, Height = asset.Height };

        var result = _project.ReplaceFlatPaletteAsset(asset, () =>
            AssetImporter.Import(_project, cellSource, cellRgba, asset.Category, asset.FolderPath, asset.DitherMode, maxColors, offsetX, offsetY,
                replacingAssetId: asset.Id, sourceCropWidth: copyWidth, sourceCropHeight: copyHeight, priority: asset.IsPriority,
                stretch: LevelStretch.Measure(decoded.Rgba32, asset.StretchMode)));
        if (!result.Success)
        {
            PixelEditor.StatusText = $"Replacing {originalName}'s image failed: {result.Error}";
            return new ImportOutcome(false, result.Reason, asset.Category, result.Error);
        }

        // Identical bookkeeping to ReQuantizeAsset's own success path: the import builds a fresh
        // GraphicsAsset object (with the old id), so everything that is NOT derived from the pixels has to
        // be carried over by hand.
        result.Asset!.Name = originalName;
        result.Asset.SortIndex = asset.SortIndex;
        result.Asset.IsLocked = asset.IsLocked;
        result.Asset.IsMapRepresentative = asset.IsMapRepresentative;
        Tree.ReplaceAssetNode(asset.Id, result.Asset, _project);

        if (asset.Category.UsesPaletteBank())
        {
            _project.CompactPaletteBank(asset.Category);
        }
        else
        {
            _undoStack.Clear();
            OnSelectionChanged();
        }

        HasUnsavedChanges = true;
        PixelEditor.StatusText = $"Replaced {originalName}'s image from \"{source.FileName}\" at {offsetX},{offsetY}.";
        return new ImportOutcome(true, ImportFailureReason.None, asset.Category, null);
    }

    /// <summary>
    /// Decodes a source image for a caller that only has its id — the Metatile Editor's "Replace
    /// image...", which needs the pixels both to preview the plan and to apply it.
    /// </summary>
    public (SourceImage Source, DecodedImage Decoded)? DecodeProjectSource(Guid sourceImageId)
    {
        if (_project.SourceImages.FirstOrDefault(s => s.Id == sourceImageId) is not { } source) return null;
        return (source, _decoder.Decode(source.FilePath));
    }

    /// <summary>
    /// "Replace image..." for a WHOLE metatile: the picked region is cut into the metatile's own grid of
    /// 8x8 pieces and each piece replaces that cell's tile in place, so the metatile keeps its name, its
    /// SortIndex (the byte every map grid cell stores for it) and every placement on every map. All the
    /// per-cell decisions live in <see cref="MetatileImageReplacer"/> (shared tiles, reserved-blank cells,
    /// mirror/rotate flags); this method is the project-and-tree bookkeeping around them.
    /// </summary>
    public ImportOutcome ReplaceMetatileImage(Metatile metatile, Guid sourceImageId, int offsetX, int offsetY, int? maxColors = null)
    {
        if (DecodeProjectSource(sourceImageId) is not { } decodedSource)
        {
            PixelEditor.StatusText = "Can't replace the image: that source image is no longer in the project.";
            return new ImportOutcome(false, ImportFailureReason.None, MetatileImageReplacer.TileCategoryOf(metatile), "Source image missing.");
        }

        var (source, decoded) = decodedSource;
        var category = MetatileImageReplacer.TileCategoryOf(metatile);
        var result = MetatileImageReplacer.Apply(_project, metatile, source, decoded.Rgba32, decoded.Width, decoded.Height, offsetX, offsetY, maxColors);

        foreach (var (oldId, newAsset) in result.ReplacedAssets)
        {
            Tree.ReplaceAssetNode(oldId, newAsset, _project);
        }
        foreach (var createdAsset in result.CreatedAssets)
        {
            Tree.AddAssetNode(createdAsset, _project);
        }

        if (result.ReplacedAssets.Count > 0 || result.CreatedAssets.Count > 0)
        {
            if (category.UsesPaletteBank()) _project.CompactPaletteBank(category);
            else
            {
                // Same reasoning as the single-asset path: a flat-palette replacement can have remapped
                // every other asset sharing the folder's palette, so any pending undo entry may reference
                // stale pixel indices.
                _undoStack.Clear();
                OnSelectionChanged();
            }
        }
        HasUnsavedChanges = true; // also when cells were only switched to the blank tile

        if (!result.Success)
        {
            var detail = string.Join("; ", result.Errors);
            PixelEditor.StatusText = $"Replacing '{metatile.Name}' picture: {result.ReplacedAssets.Count + result.CreatedAssets.Count} tile(s) done, {result.Errors.Count} failed — {detail}";
            return new ImportOutcome(false, result.Reason, category, detail);
        }

        // A new piece can look exactly like a tile already in the project: merge them, so replacing
        // several metatiles with the same picture leaves one set of tiles. 1x1 projects: skipped, see RemoveDuplicateTiles.
        var merged = 0;
        if (_project.MetatileGridSize != 1)
        {
            var touched = result.ReplacedAssets.Select(r => r.NewAsset.Id).Concat(result.CreatedAssets.Select(a => a.Id)).ToHashSet();
            var groups = TileDeduplicator.FindGroups(_project, _project.Assets.Where(a => a.Category == category), touched);
            if (groups.Count > 0)
            {
                var removed = TileDeduplicator.Apply(_project, groups);
                foreach (var asset in removed) Tree.RemoveAssetNode(asset.Id, _project);
                merged = removed.Count;
                _undoStack.Clear();
                RefreshSelectedAssetRender();
            }
        }

        var mergedText = merged > 0 ? $", {merged} duplicate tile(s) merged into identical existing ones" : "";
        PixelEditor.StatusText = $"Replaced '{metatile.Name}' picture from \"{source.FileName}\" at {offsetX},{offsetY}: {result.ReplacedAssets.Count} tile(s) replaced in place, {result.CreatedAssets.Count} new tile(s){mergedText}.";
        return new ImportOutcome(true, ImportFailureReason.None, category, null);
    }

    /// <summary>Gives many metatiles new pictures at once, see <see cref="MetatileBatchReplacer"/>. Out: null, or why nothing was changed.</summary>
    public string? ReplaceMetatileImages(IReadOnlyList<MetatilePicture> pictures, MetatileBatchSettings settings)
    {
        var result = MetatileBatchReplacer.Apply(_project, pictures, settings);
        if (result.Error is { } error)
        {
            PixelEditor.StatusText = $"Replacing images failed, nothing was changed: {error}";
            return error;
        }

        foreach (var id in result.Removed) Tree.RemoveAssetNode(id, _project);
        foreach (var asset in result.Replaced) Tree.ReplaceAssetNode(asset.Id, asset, _project);
        Tree.AddAssetNodes(result.Created, _project);
        Tree.ClearMultiSelection();
        _undoStack.Clear();
        OnSelectionChanged();
        HasUnsavedChanges = true;
        PixelEditor.StatusText = $"Replaced the picture of {result.MetatilesChanged} metatile(s): {result.Replaced.Count + result.Created.Count} new tile(s), {result.Replaced.Count + result.Removed.Count} old one(s) freed.";
        return null;
    }

    /// <summary>Gives many sprites new pictures at once, see <see cref="SpriteBatchReplacer"/>. Out: null, or why nothing was changed.</summary>
    public string? ReplaceSpriteImages(IReadOnlyList<SpritePicture> pictures, int maxColors)
    {
        var result = SpriteBatchReplacer.Apply(_project, pictures, maxColors);
        if (result.Error is { } error)
        {
            PixelEditor.StatusText = $"Replacing images failed, nothing was changed: {error}";
            return error;
        }

        foreach (var asset in result.Replaced) Tree.ReplaceAssetNode(asset.Id, asset, _project);
        Tree.ClearMultiSelection();
        _undoStack.Clear();
        OnSelectionChanged();
        HasUnsavedChanges = true;
        PixelEditor.StatusText = $"Replaced the picture of {result.Replaced.Count} sprite(s).";
        return null;
    }

    /// <summary>
    /// Rebuilds an entire category's palette from scratch — the palette BANK for a 4bpp category
    /// (<see cref="AssetCategoryExtensions.UsesPaletteBank"/>), or the ONE shared flat palette for a
    /// <see cref="AssetCategoryExtensions.SharesPaletteAcrossFolders"/> category (Sprite8Bpp/Tile8Bpp,
    /// across every sub-folder at once — a per-folder re-quantize can't free space a DIFFERENT folder is
    /// using up in the shared palette) — re-quantizing every asset in it down to at most
    /// <paramref name="maxColorsPerTile"/> colours each, keeping each asset's own existing dither mode.
    /// See <see cref="RebuildCategoryFromScratchAsync"/> for the shared engine and everything it guarantees
    /// (undo-stack clearing, reserved-blank handling, dangling-metatile-reference remapping, etc).
    /// </summary>
    public async Task ReQuantizeCategoryAsync(AssetCategory category, int maxColorsPerTile)
    {
        if (!category.UsesPaletteBank() && !category.SharesPaletteAcrossFolders()) return;

        var (succeeded, failed) = await RebuildCategoryFromScratchAsync(category, a => a.DitherMode, a => a.StretchMode, maxColorsPerTile, $"Re-quantizing {category}...");

        PixelEditor.StatusText = failed.Count == 0
            ? $"Re-quantized {succeeded} tile(s) in {category} to ≤{maxColorsPerTile} colours each."
            : $"Re-quantizing {category} failed, nothing was changed: {failed.Count} didn't fit.";
    }

    /// <summary>
    /// Shared engine for a full CATEGORY rebuild from scratch: clears the palette bank (4bpp categories)
    /// or the one shared flat palette (<see cref="AssetCategoryExtensions.SharesPaletteAcrossFolders"/>),
    /// then re-imports every asset in the category from its original source region, letting
    /// <paramref name="ditherModeFor"/> choose each asset's dither mode (so a caller can change dithering
    /// for just some assets while everyone else keeps their own) with an optional
    /// <paramref name="maxColorsPerTile"/> cap. Used by <see cref="ReQuantizeCategoryAsync"/> (every
    /// asset keeps its own dither, new colour cap) and, for <see cref="AssetCategoryExtensions.SharesPaletteAcrossFolders"/>
    /// categories only, by <see cref="ReQuantizeFolderAsync"/> (new dither for just the target folder, no
    /// colour cap) — both need this SAME "clear once, rebuild everything in one pass" approach rather than
    /// the older per-asset <see cref="ProjectState.ReplaceFlatPaletteAsset"/> incremental-compaction path
    /// (still used by <see cref="ReQuantizeAssetsAsync"/> for independent-per-folder-palette categories,
    /// i.e. Layer2), which the user found adds a stray extra colour when repeated against a palette now
    /// shared across several folders. Not undoable (the undo stack is cleared) — a bulk structural change
    /// like this can't be safely snapshotted with the current single-level undo model. All or nothing: if
    /// anything doesn't fit, the category is put back as it was (<see cref="CategorySnapshot"/>), the user is
    /// told, and the names are returned. An asset that lost its source image is rebuilt from its own pixels. The category's own reserved blank tile is
    /// never fed through re-quantization itself (it has no source image) — instead it's explicitly recreated fresh up front, and every metatile cell that
    /// referenced the old one is remapped to the new one. Each asset keeps its own original
    /// <see cref="GraphicsAsset.FolderPath"/>/<see cref="GraphicsAsset.IsLocked"/>/<see cref="GraphicsAsset.IsPriority"/>
    /// when re-imported, so a shared-palette category's sub-folder structure and per-tile flags survive
    /// the rebuild untouched.
    /// </summary>
    private async Task<(int Succeeded, List<string> Failed)> RebuildCategoryFromScratchAsync(
        AssetCategory category, Func<GraphicsAsset, DitherMode> ditherModeFor, Func<GraphicsAsset, StretchMode> stretchModeFor, int? maxColorsPerTile, string busyMessage)
    {
        var succeeded = 0;
        var failed = new List<string>();

        await RunBusyAsync(busyMessage, async progress =>
        {
            _undoStack.Clear();
            var snapshot = CategorySnapshot.Take(_project, category);

            var hasReservedBlank = category is AssetCategory.Tile4Bpp or AssetCategory.Tile8Bpp;
            var assetsInCategory = _project.Assets.Where(a => a.Category == category && !a.IsReservedBlank).OrderBy(a => a.SortIndex).ToList();
            var oldBlank = hasReservedBlank ? _project.Assets.FirstOrDefault(a => a.Category == category && a.IsReservedBlank) : null;
            var ownPixels = assetsInCategory
                .Where(a => _project.SourceImages.All(s => s.Id != a.SourceImageId))
                .ToDictionary(a => a.Id, a => TileDeduplicator.PixelsOf(_project, a));
            if (category.UsesPaletteBank()) _project.BankFor(category).Clear();
            else _project.ClearFlatPalette(category);
            foreach (var asset in assetsInCategory) _project.Assets.Remove(asset);
            if (oldBlank is not null) _project.Assets.Remove(oldBlank);

            // Recreate the reserved blank first, in the now-empty palette. Sprite4Bpp/Sprite8Bpp have no reserved-blank
            // concept at all, so this is skipped entirely for them.
            var newBlank = hasReservedBlank ? ReservedBlankAssetService.EnsureBlankTile(_project, category) : null;

            var replaced = new List<(Guid OldId, GraphicsAsset New)>();

            if (oldBlank is not null && newBlank is not null)
            {
                _project.RemapAssetReferences(oldBlank.Id, newBlank.Id);
                replaced.Add((oldBlank.Id, newBlank));
            }

            try
            {
                await Task.Run(() =>
                {
                    for (var i = 0; i < assetsInCategory.Count; i++)
                    {
                        var asset = assetsInCategory[i];
                        progress.Report(new BusyProgress($"Re-quantizing {category}: {asset.Name} ({i + 1}/{assetsInCategory.Count})...", i + 1, assetsInCategory.Count));

                        // No source image left: the pixels it has now, already converted.
                        var source = _project.SourceImages.FirstOrDefault(s => s.Id == asset.SourceImageId);
                        var cellSource = new SourceImage { Id = asset.SourceImageId ?? Guid.NewGuid(), FileName = asset.Name, FilePath = source?.FilePath ?? "", Width = asset.Width, Height = asset.Height };
                        byte[] cellRgba;
                        var stretch = default(LevelStretch);
                        if (source is null)
                        {
                            cellRgba = ownPixels[asset.Id];
                        }
                        else
                        {
                            var decoded = _decoder.Decode(source.FilePath);
                            var rect = new PixelRect(asset.SourceOffsetX, asset.SourceOffsetY, asset.Width, asset.Height);
                            cellRgba = TileTurn.Apply(PixelRectExtractor.Extract(decoded.Rgba32, decoded.Width, rect), 4, asset.SourceTurn);
                            stretch = LevelStretch.Measure(decoded.Rgba32, stretchModeFor(asset));
                        }

                        ImportResult Import() => AssetImporter.Import(_project, cellSource, cellRgba, category, asset.FolderPath, source is null ? DitherMode.None : ditherModeFor(asset), maxColorsPerTile,
                            asset.SourceOffsetX, asset.SourceOffsetY, replacingAssetId: asset.Id, priority: asset.IsPriority, stretch: stretch, keepFolderInOnePalette: false);
                        var result = Import();
                        if (result.Reason == ImportFailureReason.PaletteOverflow && PaletteBankOptimizer.Optimize(_project, category).Success) result = Import();

                        if (result.Success)
                        {
                            result.Asset!.Name = asset.Name;
                            result.Asset.SortIndex = asset.SortIndex; // full category rebuild replaces every asset; keep original relative order
                            result.Asset.IsLocked = asset.IsLocked;
                            result.Asset.IsMapRepresentative = asset.IsMapRepresentative;
                            result.Asset.SourceTurn = asset.SourceTurn;
                            replaced.Add((asset.Id, result.Asset));
                            succeeded++;
                        }
                        else
                        {
                            failed.Add(asset.Name);
                        }
                    }
                });
            }
            catch
            {
                snapshot.Restore();
                throw;
            }

            if (failed.Count > 0)
            {
                snapshot.Restore();
                OnSelectionChanged();
                return;
            }

            // Every tile has a valid palette again: put each animation folder back into one.
            if (category == AssetCategory.Tile4Bpp && TileBankPalette.AlignAll(_project) is { Count: > 0 } paletteErrors)
            {
                ScrollableMessageWindow.Show(string.Join("\n", paletteErrors), "Animation folders", MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            foreach (var (oldId, newAsset) in replaced) Tree.ReplaceAssetNode(oldId, newAsset, _project);

            HasUnsavedChanges = true;
        });

        if (failed.Count > 0)
        {
            ScrollableMessageWindow.Show(
                $"Nothing was changed: the palettes have no room for {failed.Count} image(s). Use fewer colours, or no dithering, and try again.\n\n{string.Join("\n", failed)}",
                "Re-quantize", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        return (succeeded, failed);
    }

    /// <summary>
    /// Called from the palette strip's "Optimize bank" button (only visible while a 4bpp bank is
    /// shown). Re-packs every tile/sprite in the bank into as few slots as possible via
    /// <see cref="PaletteBankOptimizer"/> — colours never change, no asset can be removed (it's
    /// all-or-nothing: if any tile's colours somehow can't be placed, nothing is changed at all),
    /// only slot assignments shift. Not undoable (clears the undo stack), same reasoning as the
    /// other bulk palette operations.
    /// </summary>
    /// <summary>Repacks a 4bpp bank into as few slots as possible (see <see cref="PaletteBankOptimizer"/>)
    /// with NO confirmation prompt — used by the palette-overflow flow to try to make room before asking
    /// the user to reduce colours, since the 16-slot bank is tight. Colours never change, only which slot
    /// each sprite/tile reads from. Clears the undo stack (bulk palette change) and marks the project dirty.
    /// Returns true if the repack actually reduced the slot count.</summary>
    public async Task<bool> TryOptimizeBankToMakeRoomAsync(AssetCategory category)
    {
        if (!category.UsesPaletteBank()) return false;

        var result = await Task.Run(() => PaletteBankOptimizer.Optimize(_project, category));
        if (!result.Success) return false;

        _undoStack.Clear();
        HasUnsavedChanges = true;
        OnSelectionChanged();
        return result.SlotsAfter < result.SlotsBefore;
    }

    private async Task OptimizeCurrentBankAsync()
    {
        if (PaletteStrip.CurrentBank?.Category is not { } category) return;

        var confirm = MessageBox.Show(
            $"Re-optimize the {category} palette bank? This may move some tiles/sprites to a different (or new) palette slot to reduce how many slots are used overall — the colours themselves never change. Not undoable.",
            "Optimize palette bank", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        await RunBusyAsync($"Optimizing {category} palette bank...", async _ =>
        {
            var result = await Task.Run(() => PaletteBankOptimizer.Optimize(_project, category));

            if (!result.Success)
            {
                PixelEditor.StatusText = $"Couldn't optimize {category}: {result.Error}";
                return;
            }

            _undoStack.Clear();
            HasUnsavedChanges = true;

            OnSelectionChanged(); // re-derive whatever's shown (palette strip / bitmap) first — slot assignments and indices may have moved
            PixelEditor.StatusText = result.SlotsBefore == result.SlotsAfter
                ? $"Optimized {category}: already using the fewest slots possible ({result.SlotsAfter}/{PaletteBank.MaxSlots})."
                : $"Optimized {category}: {result.SlotsBefore} → {result.SlotsAfter} palette(s) used.";
        });
    }

    /// <summary>Called by the tree view (Ctrl+R) to start re-quantizing the currently selected asset.</summary>
    /// <summary>Drag-and-drop from the tree: move an asset into another folder of the same category. Only
    /// the shared-palette categories (Sprite4Bpp / Sprite8Bpp / Tile8Bpp) offer this — the palette is
    /// shared so no re-quantize is needed, just a FolderPath change. Blocked (with a message) if the move
    /// would take a currently-referenced asset out of the root, since a sub-folder asset can't be map-placed
    /// or used in a metatile.</summary>
    public void MoveAssetToFolder(Guid assetId, string targetFolderPath)
    {
        var asset = _project.Assets.FirstOrDefault(a => a.Id == assetId);
        if (asset is null || !asset.Category.SubfoldersShareOneExportRow()) return;

        var check = ReferenceIntegrityService.CanMoveAssetToFolder(_project, asset, targetFolderPath);
        if (!check.CanDelete)
        {
            MessageBox.Show(check.BlockingReason, "Can't move", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (Tree.MoveAssetToFolder(assetId, targetFolderPath, _project))
        {
            HasUnsavedChanges = true;
            PixelEditor.StatusText = $"Moved {asset.Name} to {targetFolderPath}.{AlignFolderPalette(asset, targetFolderPath)}";
        }
    }

    [RelayCommand]
    private void RequestReQuantize()
    {
        if (Tree.SelectedNode is not { IsFolder: false, AssetId: { } assetId }) return;
        RequestReQuantizeById(assetId);
    }

    /// <summary>Same as the Ctrl+R command, but for an explicit asset id — used by the tree's right-click "Re-quantize..." menu item, which doesn't go through tree selection.</summary>
    public void RequestReQuantizeById(Guid assetId)
    {
        var asset = _project.Assets.FirstOrDefault(a => a.Id == assetId);
        if (asset is null) return;
        ReQuantizeRequested?.Invoke(assetId, asset.DitherMode, asset.StretchMode, asset.Category);
    }

    /// <summary>Whether another asset (not <paramref name="assetId"/> itself) already uses this name — names become ASM export labels, so they must be unique project-wide. Case-insensitive, since not every Z80 assembler treats labels as case-sensitive.</summary>
    public bool IsAssetNameTaken(Guid assetId, string name) =>
        _project.Assets.Any(a => a.Id != assetId && string.Equals(a.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Renames a tile/sprite — updates both the stored asset (used as its ASM export label) and its tree display.</summary>
    public void RenameAsset(Guid assetId, string newName)
    {
        newName = newName.Trim();
        if (string.IsNullOrWhiteSpace(newName)) return;

        var asset = _project.Assets.FirstOrDefault(a => a.Id == assetId);
        if (asset is null) return;

        if (IsAssetNameTaken(assetId, newName))
        {
            PixelEditor.StatusText = $"Rename failed: \"{newName}\" is already used by another tile/sprite (names must be unique — they become ASM labels).";
            return;
        }

        asset.Name = newName;
        var node = Tree.FindLeafNode(assetId);
        if (node is not null) node.Name = newName;

        if (_selectedAsset?.Id == assetId) ImageViewer.SelectedAssetName = newName;

        HasUnsavedChanges = true;
        PixelEditor.StatusText = $"Renamed to {newName}.";
    }

    /// <summary>
    /// Re-quantizes every tile/sprite/Layer2 image currently placed in ONE specific folder, using
    /// the given dithering — scoped to that folder alone. Deliberately NOT scoped by source image:
    /// the same source image can legitimately be dropped into several folders (each with its own
    /// palette) and each needs to be free to use different dithering, so a folder-level trigger is
    /// the only grain that makes sense — re-quantizing here must never touch assets sitting in a
    /// different folder just because they happen to share a source image. Triggered from the tree's
    /// folder right-click menu. Overflows are reported but NOT individually dialog-prompted (that
    /// would be a dialog per tile) — use the per-tile Ctrl+R / Re-quantize... flow (which does
    /// prompt) for any that fail here. Can touch many assets at once, so it runs off the UI thread
    /// behind a busy indicator.
    ///
    /// For a <see cref="AssetCategoryExtensions.SharesPaletteAcrossFolders"/> category (Sprite8Bpp/Tile8Bpp)
    /// this goes through <see cref="RebuildCategoryFromScratchAsync"/> instead of the older per-asset
    /// <see cref="ReQuantizeAssetsAsync"/> path — the whole category gets rebuilt in one clean pass (every
    /// OTHER folder's assets keep their own existing dither mode, only this folder's get
    /// <paramref name="newDitherMode"/>), because the incremental remove/compact/re-import
    /// <see cref="ProjectState.ReplaceFlatPaletteAsset"/> does per asset showed a stray extra colour
    /// appearing when run repeatedly against a palette now shared across several folders.
    /// </summary>
    /// <returns>Ids of assets left unchanged by palette overflow, for the caller to resolve one by one.</returns>
    public async Task<List<Guid>> ReQuantizeFolderAsync(AssetCategory category, string folderPath, DitherMode newDitherMode, StretchMode newStretchMode)
    {
        var affected = _project.Assets.Where(a => a.Category == category && a.FolderPath == folderPath).ToList();
        if (affected.Count == 0)
        {
            PixelEditor.StatusText = "This folder has no tiles/sprites to re-quantize yet.";
            return [];
        }

        // A category whose sub-folders share one palette (8bpp's flat palette, Sprite4Bpp's 16-slot bank):
        // a per-folder re-quantize can't free space another sub-folder is holding in that shared palette,
        // so the whole category is rebuilt in one pass, applying the new dither only to the target folder.
        if (category.SubfoldersShareOneExportRow())
        {
            var (succeeded, failed) = await RebuildCategoryFromScratchAsync(
                category, a => a.FolderPath == folderPath ? newDitherMode : a.DitherMode,
                a => a.FolderPath == folderPath ? newStretchMode : a.StretchMode, maxColorsPerTile: null, "Re-quantizing folder...");

            PixelEditor.StatusText = failed.Count == 0
                ? $"Re-quantized {succeeded} tile(s)/sprite(s) in this folder (dither: {newDitherMode}, stretch: {newStretchMode})."
                : $"Re-quantizing this folder failed, nothing was changed: {failed.Count} didn't fit.";
            return [];
        }

        return await ReQuantizeAssetsAsync(affected, newDitherMode, newStretchMode, "Re-quantizing folder...", "in this folder");
    }

    /// <summary>
    /// Re-quantizes an explicit set of tiles/sprites — the tree's "Re-quantize N selected..."
    /// context menu action, for a Ctrl/Shift-click multi-selection. All given ids must share one
    /// category (the tree's context menu disables this action otherwise, so it can safely assume
    /// that here); same per-asset flow and overflow reporting as <see cref="ReQuantizeFolderAsync"/>,
    /// just scoped to an explicit id set instead of a whole folder.
    /// </summary>
    /// <returns>Ids of assets left unchanged by palette overflow, for the caller to resolve one by one.</returns>
    public async Task<List<Guid>> ReQuantizeSelectedAsync(IReadOnlyList<Guid> assetIds, DitherMode newDitherMode, StretchMode newStretchMode)
    {
        var affected = _project.Assets.Where(a => assetIds.Contains(a.Id)).ToList();
        if (affected.Count == 0) return [];

        return await ReQuantizeAssetsAsync(affected, newDitherMode, newStretchMode, "Re-quantizing selected...", "in the selection");
    }

    /// <summary>Result of <see cref="ReQuantizeBatch"/>: what was replaced, what kept its old picture, what has no source image.</summary>
    private sealed record ReQuantizeBatchResult(
        List<(Guid OldId, GraphicsAsset New)> Replaced, List<(GraphicsAsset Asset, ImportFailureReason Reason)> Failed, List<string> MissingSource);

    /// <summary>
    /// In: assets, dither and stretch for each. Re-converts them from their source images; a failed one stays as it was.
    /// Runs on a background thread, touches no UI: the caller updates the tree from the result.
    /// </summary>
    private ReQuantizeBatchResult ReQuantizeBatch(IReadOnlyList<GraphicsAsset> affected, Func<GraphicsAsset, DitherMode> ditherOf,
        Func<GraphicsAsset, StretchMode> stretchOf, IProgress<BusyProgress> progress)
    {
        var result = new ReQuantizeBatchResult([], [], []);
        var decodedBySourceId = new Dictionary<Guid, DecodedImage>();
        var stretchBySource = new Dictionary<(Guid, StretchMode), LevelStretch>();

        for (var i = 0; i < affected.Count; i++)
        {
            var asset = affected[i];
            progress.Report(new BusyProgress($"Re-quantizing {asset.Name} ({i + 1}/{affected.Count})...", i + 1, affected.Count));

            if (asset.SourceImageId is not { } sourceId ||
                _project.SourceImages.FirstOrDefault(s => s.Id == sourceId) is not { } source)
            {
                result.MissingSource.Add(asset.Name);
                continue;
            }

            if (!decodedBySourceId.TryGetValue(sourceId, out var decoded))
                decodedBySourceId[sourceId] = decoded = _decoder.Decode(source.FilePath);

            // Measured over the whole picture, so once per source and mode, not per asset.
            var stretchMode = stretchOf(asset);
            if (!stretchBySource.TryGetValue((sourceId, stretchMode), out var stretch))
                stretchBySource[(sourceId, stretchMode)] = stretch = LevelStretch.Measure(decoded.Rgba32, stretchMode);

            var cellRgba = BuildCellRgba(decoded, asset);
            var cellSource = new SourceImage { Id = source.Id, FileName = asset.Name, FilePath = source.FilePath, Width = asset.Width, Height = asset.Height };

            // Frees this asset's OWN colours before attempting the replacement, otherwise an asset that
            // already uses most of a tight flat palette would be blocked by its own discarded colours.
            // All-or-nothing per asset: a failure restores it and every sibling the compaction touched.
            var import = _project.ReplaceFlatPaletteAsset(asset, () =>
                AssetImporter.Import(_project, cellSource, cellRgba, asset.Category, asset.FolderPath, ditherOf(asset), null, asset.SourceOffsetX, asset.SourceOffsetY, replacingAssetId: asset.Id,
                    sourceCropWidth: asset.SourceCropWidth, sourceCropHeight: asset.SourceCropHeight, priority: asset.IsPriority,
                    stretch: stretch));
            if (!import.Success)
            {
                result.Failed.Add((asset, import.Reason));
                continue;
            }

            import.Asset!.Name = asset.Name;
            import.Asset.SortIndex = asset.SortIndex; // keep its original export/tile-index position
            import.Asset.IsLocked = asset.IsLocked;   // IsPriority is already carried by the import's `priority:` arg above
            import.Asset.IsMapRepresentative = asset.IsMapRepresentative;
            import.Asset.SourceTurn = asset.SourceTurn;
            result.Replaced.Add((asset.Id, import.Asset));
        }

        // ReplaceFlatPaletteAsset doesn't drop bank slots left without users, so do it once after the batch.
        foreach (var category in result.Replaced.Select(r => r.New.Category).Distinct().Where(c => c.UsesPaletteBank()))
            _project.CompactPaletteBank(category);

        return result;
    }

    private async Task<List<Guid>> ReQuantizeAssetsAsync(List<GraphicsAsset> affected, DitherMode newDitherMode, StretchMode newStretchMode, string busyMessage, string scopeDescription)
    {
        var overflowedIds = new List<Guid>();
        await RunBusyAsync(busyMessage, async progress =>
        {
            var batch = await Task.Run(() => ReQuantizeBatch(affected, _ => newDitherMode, _ => newStretchMode, progress));
            var replaced = batch.Replaced;
            var succeeded = replaced.Count;
            var missingSource = batch.MissingSource;
            var overflowedAssets = batch.Failed.Where(f => f.Reason is ImportFailureReason.PaletteOverflow or ImportFailureReason.FlatPaletteFull).Select(f => f.Asset).ToList();
            var overflowed = overflowedAssets.Select(a => a.Name).ToList();
            overflowedIds.AddRange(overflowedAssets.Select(a => a.Id));

            foreach (var (oldId, newAsset) in replaced) Tree.ReplaceAssetNode(oldId, newAsset, _project);

            if (succeeded > 0)
            {
                HasUnsavedChanges = true;
                // Palette compaction above can remap every surviving asset's pixel indices — any
                // pending undo entry (e.g. a delete-with-restore) could point at now-stale indices.
                _undoStack.Clear();
                OnSelectionChanged(); // re-derive whatever's shown — palette contents/positions may have moved
            }

            var problems = new List<string>();
            if (overflowed.Count > 0) problems.Add($"{overflowed.Count} hit palette overflow and were left unchanged: {string.Join(", ", overflowed)}");
            if (missingSource.Count > 0) problems.Add($"{missingSource.Count} have no source image left and were skipped: {string.Join(", ", missingSource)}");

            PixelEditor.StatusText = problems.Count == 0
                ? $"Re-quantized {succeeded} tile(s)/sprite(s) {scopeDescription} (dither: {newDitherMode}, stretch: {newStretchMode})."
                : $"Re-quantized {succeeded}; {string.Join("; ", problems)}.";
        });
        return overflowedIds;
    }

    /// <summary>Called by the pixel editor view when a paint stroke (mouse down) starts, so every pixel touched during the drag is captured as one undo step instead of one step per pixel.</summary>
    public void BeginPaintStroke()
    {
        _strokeOriginalIndices.Clear();
        _strokeAsset = _selectedAsset;
    }

    /// <summary>Called by the pixel editor view when the user paints a pixel, using the currently selected palette swatch as the colour. Restricted to the asset's own assigned palette by construction — there is no way to pass an out-of-palette colour here.</summary>
    public void PaintPixel(int x, int y)
    {
        if (_selectedAsset is null) return;
        if (PaletteStrip.SelectedSwatchIndex is not { } newIndex)
        {
            PixelEditor.StatusText = "Pick a palette colour first (click a swatch above), then paint.";
            return;
        }

        var asset = _selectedAsset;
        var oldIndex = AssetPixelEditor.GetPixelIndex(asset, x, y);
        if (oldIndex == newIndex) return;

        if (asset == _strokeAsset)
        {
            _strokeOriginalIndices.TryAdd((x, y), oldIndex);
        }

        AssetPixelEditor.SetPixelIndex(asset, x, y, newIndex);
        RefreshSelectedAssetRender();
        HasUnsavedChanges = true;
    }

    /// <summary>Called by the pixel editor view when a paint stroke ends (mouse up) — commits the whole stroke as a single undo step.</summary>
    public void EndPaintStroke()
    {
        if (_strokeAsset is null || _strokeOriginalIndices.Count == 0)
        {
            _strokeAsset = null;
            return;
        }

        var asset = _strokeAsset;
        var restores = new Dictionary<(int X, int Y), int>(_strokeOriginalIndices);
        DropStaleUndo();
        _undoStack.Push(() =>
        {
            foreach (var (pixel, oldIndex) in restores)
            {
                AssetPixelEditor.SetPixelIndex(asset, pixel.X, pixel.Y, oldIndex);
            }
            RefreshSelectedAssetRender();
        });

        _strokeOriginalIndices.Clear();
        _strokeAsset = null;
    }

    /// <summary>Eyedropper: called when the user Ctrl+clicks a pixel in either the viewer or the pixel editor — picks that pixel's palette index as the current paint colour.</summary>
    public void PickColorAt(int x, int y)
    {
        if (_selectedAsset is null) return;
        if (x < 0 || y < 0 || x >= _selectedAsset.Width || y >= _selectedAsset.Height) return;

        var index = AssetPixelEditor.GetPixelIndex(_selectedAsset, x, y);
        PaletteStrip.SelectSwatch(index);
        PixelEditor.StatusText = $"Picked colour at ({x},{y}) — palette index {index}.";
    }

    [RelayCommand]
    private void Undo()
    {
        DropStaleUndo();
        if (_undoStack.Count == 0) return;
        _undoStack.Pop().Invoke();
        HasUnsavedChanges = true;
        PixelEditor.StatusText = "Undone.";
    }

    /// <summary>
    /// Deletes whatever's currently multi-selected (Ctrl/Shift-click in the tree), or — if nothing's
    /// multi-selected — the single last-clicked node. Always safe: palette banks/folder palettes and
    /// source images are independent, standing objects that never require a specific asset to exist,
    /// so there is no consistency conflict to check for — deleting an asset only ever removes that
    /// one row from the project.
    /// </summary>
    [RelayCommand]
    private void DeleteSelected()
    {
        var targetIds = Tree.GetMultiSelectedAssetIds();
        if (targetIds.Count == 0 && Tree.SelectedNode is { IsFolder: false, AssetId: { } singleId })
        {
            targetIds = [singleId];
        }

        if (targetIds.Count == 0)
        {
            // No leaf asset checked/selected — if the Delete key was pressed while a user-created
            // folder is selected instead, delegate to DeleteFolder so Delete behaves consistently
            // everywhere in the tree, not just on leaves (folders were previously only deletable
            // via their right-click menu).
            if (Tree.SelectedNode is { IsFolder: true, IsCategoryRoot: false } folderNode)
            {
                DeleteFolder(folderNode);
            }
            return;
        }

        var targetAssets = targetIds
            .Select(id => _project.Assets.FirstOrDefault(a => a.Id == id))
            .Where(asset => asset is not null)
            .Select(asset => asset!)
            .ToList();

        // The reserved blank tile is still unconditionally undeletable — unrelated to the cascade below,
        // it has no "delete it too" option, ever.
        var reservedBlanks = targetAssets.Where(a => a.IsReservedBlank).ToList();
        if (reservedBlanks.Count > 0)
        {
            var reasons = reservedBlanks.Select(a => $"Cannot delete '{a.Name}': it's the reserved blank tile every map's grid layer relies on.");
            ScrollableMessageWindow.Show(string.Join("\n", reasons), "Cannot delete", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // A locked asset is an unconditional block — the cascade below deliberately overrides the
        // "used in a metatile / placed on a map" checks, but not this one (see GraphicsAsset.IsLocked).
        var locked = targetAssets.Where(a => a.IsLocked).ToList();
        if (locked.Count > 0)
        {
            var reasons = locked.Select(a => $"Cannot delete '{a.Name}': it is locked. Unlock it first.");
            ScrollableMessageWindow.Show(string.Join("\n", reasons), "Cannot delete", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Tiles used in metatiles / sprites placed on maps are no longer a hard block — see
        // CascadeDeletionService's own doc comment. The confirmation dialog spells out everything that
        // would ALSO go: metatiles containing a deleted tile, the map cells that placed them (become
        // Blank), and every map placement of a deleted sprite.
        var impact = CascadeDeletionService.PlanAssetDeletion(_project, targetAssets);

        var confirmLines = new List<string>
        {
            targetAssets.Count == 1 ? "Delete this tile/sprite?" : $"Delete {targetAssets.Count} selected tiles/sprites?"
        };
        if (!impact.IsEmpty)
        {
            if (impact.AffectedMetatiles.Count > 0)
            {
                confirmLines.Add($"Also deletes {impact.AffectedMetatiles.Count} metatile(s) that use them: {string.Join(", ", impact.AffectedMetatiles.Select(m => m.Name))}.");
                confirmLines.AddRange(AutoTiler.DescribeLosses(_project, impact.AffectedMetatiles));
            }
            if (impact.AffectedMapCells.Count > 0)
            {
                var cellDetail = string.Join(", ", impact.AffectedMapCells.Select(x => $"{x.Map.Name} ({x.CellCount} cell(s))"));
                confirmLines.Add($"{impact.AffectedMapCells.Sum(x => x.CellCount)} map cell(s) will become Blank (the Map Editor still shows them faintly): {cellDetail}.");
            }
            if (impact.AffectedSpritePlacements.Count > 0)
            {
                var placementDetail = string.Join(", ", impact.AffectedSpritePlacements.Select(x => $"{x.Map.Name} ({x.PlacementCount})"));
                confirmLines.Add($"{impact.AffectedSpritePlacements.Sum(x => x.PlacementCount)} sprite placement(s) will be removed: {placementDetail}.");
            }
            confirmLines.Add("This cannot be undone.");
        }

        var confirm = ScrollableMessageWindow.Show(string.Join("\n", confirmLines), "Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        ExecuteConfirmedAssetDeletion(targetAssets, impact);
    }

    /// <summary>
    /// Shared tail of every already-confirmed bulk tile/sprite delete (multi-select Delete, and the
    /// tree's "Delete unused" sweep): run the cascade the caller planned, remove the assets and their
    /// tree nodes, compact any palette left with orphaned colours, and push an undo — but ONLY when
    /// nothing cascaded and no palette was compacted (a map/metatile change or a palette re-index can't
    /// be safely snapshotted, same call <see cref="DeleteFolder"/>/<see cref="DeleteSourceImage"/> make).
    /// The caller owns the confirmation dialog and its own final status text (this sets a generic one).
    /// </summary>
    private void ExecuteConfirmedAssetDeletion(IReadOnlyList<GraphicsAsset> targetAssets, CascadeDeletionImpact impact)
    {
        if (!impact.IsEmpty)
        {
            CascadeDeletionService.ExecuteAssetDeletion(_project, targetAssets, impact);
        }

        var removed = new List<GraphicsAsset>();
        var affectedFlatFolders = new HashSet<(AssetCategory Category, string FolderPath)>();
        var affectedBankCategories = new HashSet<AssetCategory>();
        foreach (var asset in targetAssets)
        {
            _project.RemoveAsset(asset.Id);
            Tree.RemoveAssetNode(asset.Id, _project); // clears SelectedNode (and so the edit panels, via OnSelectionChanged) if this was the selected asset
            removed.Add(asset);
            if (asset.Category.UsesPaletteBank()) affectedBankCategories.Add(asset.Category);
            else affectedFlatFolders.Add((asset.Category, asset.FolderPath));
        }

        Tree.ClearMultiSelection();
        if (removed.Count == 0) return;

        // A flat folder palette (or, for tile/sprite 4bpp, a bank slot) can lose colours no other
        // surviving asset still uses — compact it so that space is usable again. This remaps every
        // surviving asset's pixel indices, so a plain undo that just re-adds the removed assets back
        // with their OLD indices would point at the wrong colours; clear undo instead, same as every
        // other operation in this codebase that rebuilds a shared palette. The cascade above (metatile/
        // map changes) is likewise not undoable, for the same "too complex to safely snapshot" reasoning
        // DeleteFolder/DeleteSourceImage already use.
        if (affectedFlatFolders.Count > 0 || affectedBankCategories.Count > 0 || !impact.IsEmpty)
        {
            foreach (var (category, folderPath) in affectedFlatFolders)
            {
                _project.CompactFlatPalette(category, folderPath);
            }
            foreach (var category in affectedBankCategories)
            {
                _project.CompactPaletteBank(category);
            }
            _undoStack.Clear();
            RefreshSelectedAssetRender();
            PixelEditor.StatusText = impact.IsEmpty
                ? $"Deleted {removed.Count} tile(s)/sprite(s) and freed unused palette colours."
                : $"Deleted {removed.Count} tile(s)/sprite(s), {impact.AffectedMetatiles.Count} metatile(s), and updated affected map(s).";
        }
        else
        {
            DropStaleUndo();
            _undoStack.Push(() =>
            {
                foreach (var asset in removed)
                {
                    _project.Assets.Add(asset);
                    Tree.AddAssetNode(asset, _project);
                }
            });
            PixelEditor.StatusText = $"Deleted {removed.Count} tile(s)/sprite(s).";
        }

        HasUnsavedChanges = true;
    }

    /// <summary>
    /// Right-click "Delete unused..." on a category root or one of its sub-folders — deletes every
    /// tile/sprite in scope that no map places (directly, or via any metatile) and that isn't locked or
    /// the reserved blank. Layer2 folders have no "unused" concept and are a no-op. Scope is the whole
    /// category for a category root, or exactly one sub-folder otherwise.
    /// </summary>
    public void DeleteUnusedAssets(TreeNodeViewModel folderNode)
    {
        if (!folderNode.IsFolder || folderNode.Category is not { } category) return;

        var scope = category.IsLayer2()
            ? new List<GraphicsAsset>()
            : folderNode.IsCategoryRoot
                ? _project.Assets.Where(a => a.Category == category).ToList()
                : _project.Assets.Where(a => a.Category == category && a.FolderPath == folderNode.FolderPath).ToList();

        // A raw tile bank (a Tile4Bpp sub-folder holding animation frames, see
        // AssetCategoryExtensions.IsRawTileBankFolder) is never "used" by this test: no map places a frame
        // and no metatile references one, because frames exist to be copied over a tile's pattern by the
        // game's own code. Sweeping them would delete the whole animation, so they are excluded outright
        // rather than relying on the user having locked every frame.
        var unused = scope
            .Where(a => !a.Category.IsRawTileBankFolder(a.FolderPath))
            .Where(a => CascadeDeletionService.IsAssetUnused(_project, a))
            .ToList();
        var lockedInScope = scope.Count(a => a.IsLocked);

        if (unused.Count == 0)
        {
            PixelEditor.StatusText = lockedInScope > 0
                ? $"No unused tiles/sprites to delete in \"{folderNode.Name}\" ({lockedInScope} locked and left alone)."
                : $"No unused tiles/sprites to delete in \"{folderNode.Name}\".";
            return;
        }

        var noun = category is AssetCategory.Sprite4Bpp or AssetCategory.Sprite8Bpp ? "sprite" : "tile";
        var confirmLines = new List<string>
        {
            $"Delete {unused.Count} unused {noun}(s) from \"{folderNode.Name}\"?",
            "",
            string.Join(", ", unused.Select(a => a.Name)),
            "",
            $"These {noun}s are not referenced by any metatile or placed on any map in this project. They may still",
            $"be used directly by your game code (animation frames, procedurally drawn {noun}s), which this tool",
            "cannot detect. Lock a tile/sprite to protect it from this.",
            "",
            $"Deleting also renumbers the export indices of every remaining {noun} in this category: any index",
            "hardcoded in your code will need updating.",
        };
        if (lockedInScope > 0) confirmLines.Add($"\n{lockedInScope} locked {noun}(s) in this folder are left alone.");
        confirmLines.Add("\nThis cannot be undone.");

        if (ScrollableMessageWindow.Show(string.Join("\n", confirmLines), "Delete unused", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        var impact = CascadeDeletionService.PlanAssetDeletion(_project, unused);
        ExecuteConfirmedAssetDeletion(unused, impact);
        PixelEditor.StatusText = $"Deleted {unused.Count} unused {noun}(s) from \"{folderNode.Name}\".";
    }

    /// <summary>
    /// Right-click "Remove duplicate tiles..." on a Tile4Bpp root or a Tile8Bpp folder: tiles with the same
    /// final colours are merged into one, metatile cells move to the kept tile. Asks first.
    /// Not on 1x1 projects: each tile there has its own 1x1 metatile, merging would leave two metatiles on one tile.
    /// </summary>
    public void RemoveDuplicateTiles(TreeNodeViewModel folderNode)
    {
        if (!folderNode.IsFolder || folderNode.Category is not { } category || !TileDeduplicator.IsTileCategory(category)) return;
        if (_project.MetatileGridSize == 1)
        {
            PixelEditor.StatusText = "Remove duplicate tiles is not available in a 1x1 metatile project.";
            return;
        }

        var scope = folderNode.IsCategoryRoot
            ? _project.Assets.Where(a => a.Category == category).ToList()
            : _project.Assets.Where(a => a.Category == category && a.FolderPath == folderNode.FolderPath).ToList();
        var groups = TileDeduplicator.FindGroups(_project, scope);

        if (groups.Count == 0)
        {
            PixelEditor.StatusText = $"No duplicate tiles in \"{folderNode.Name}\".";
            return;
        }

        var count = groups.Sum(g => g.Duplicates.Count);
        var confirmLines = new List<string>
        {
            $"Remove {count} duplicate tile(s) from \"{folderNode.Name}\"?",
            "",
        };
        foreach (var group in groups)
        {
            confirmLines.Add($"{string.Join(", ", group.Duplicates.Select(a => a.Name))}  ->  {group.Keeper.Name}");
        }
        confirmLines.Add("");
        confirmLines.Add("Every metatile cell that showed a removed tile will show the kept one (same picture).");
        confirmLines.Add("Locked tiles, animation frames and animation targets are left alone.");
        confirmLines.Add("Removing renumbers the export indices of the remaining tiles: any index hardcoded in your code will need updating.");
        confirmLines.Add("");
        confirmLines.Add("This cannot be undone.");

        if (ScrollableMessageWindow.Show(string.Join("\n", confirmLines), "Remove duplicate tiles", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        var removed = TileDeduplicator.Apply(_project, groups);
        foreach (var asset in removed) Tree.RemoveAssetNode(asset.Id, _project);
        Tree.ClearMultiSelection();
        _undoStack.Clear();
        RefreshSelectedAssetRender();
        HasUnsavedChanges = true;
        PixelEditor.StatusText = $"Removed {removed.Count} duplicate tile(s) from \"{folderNode.Name}\".";
    }

    /// <summary>
    /// Right-click "Save atlas as PNG..." on a sprite or tile folder. One cell per picture, row by row in
    /// export order, 1:1 pixels in final Next colours, transparent stays transparent; picture size is the
    /// smallest power of two that fits (see <see cref="AtlasLayout"/>).
    /// What goes in: sprites for a sprite folder; metatiles of the folder's Kind for a tile folder
    /// (a Tile8Bpp sub-folder: the metatiles using its tiles), with cell mirror/rotate/palette override applied;
    /// plain tiles on a 1x1 project and in Tile4Bpp sub-folders (animation frames, no metatiles there).
    /// </summary>
    public void SaveAtlasPng(TreeNodeViewModel folderNode)
    {
        if (!folderNode.IsFolder || folderNode.Category is not { } category || category.IsLayer2()) return;

        var assets = (folderNode.IsCategoryRoot
                ? _project.Assets.Where(a => a.Category == category)
                : _project.Assets.Where(a => a.Category == category && a.FolderPath == folderNode.FolderPath))
            .OrderBy(a => a.SortIndex)
            .ToList();

        var useMetatiles = TileDeduplicator.IsTileCategory(category)
            && _project.MetatileGridSize != 1
            && !category.IsRawTileBankFolder(folderNode.FolderPath ?? category.ToFolderPath());

        List<BitmapSource> pictures;
        string noun;
        if (useMetatiles)
        {
            var kind = category == AssetCategory.Tile4Bpp ? MetatileKind.FourBpp : MetatileKind.EightBpp;
            var folderTileIds = assets.Select(a => a.Id).ToHashSet();
            pictures = _project.Metatiles
                .Where(m => m.Kind == kind)
                .Where(m => folderNode.IsCategoryRoot || m.Cells.Any(c => folderTileIds.Contains(c.TileAssetId)))
                .OrderBy(m => m.SortIndex)
                .Select(m => (BitmapSource)TileGridBitmapRenderer.RenderMetatile(m, _project))
                .ToList();
            noun = "metatile(s)";
        }
        else
        {
            pictures = assets.Select(a => (BitmapSource)NextBitmapRenderer.Render(a, _project)).ToList();
            noun = category.IsSprite() ? "sprite(s)" : "tile(s)";
        }

        if (pictures.Count == 0)
        {
            PixelEditor.StatusText = $"Nothing to save: \"{folderNode.Name}\" has no {noun}.";
            return;
        }

        var cellWidth = pictures.Max(p => p.PixelWidth);
        var cellHeight = pictures.Max(p => p.PixelHeight);
        var layout = AtlasLayout.Compute(pictures.Count, cellWidth, cellHeight);

        // Folder names are paths ("tile/4bpp/images"): no slashes or other bad characters in the file name.
        var invalid = Path.GetInvalidFileNameChars();
        var baseName = new string(folderNode.Name.Select(ch => invalid.Contains(ch) || ch == '/' || ch == '\\' ? '_' : ch).ToArray());

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save atlas as PNG",
            Filter = "PNG image (*.png)|*.png",
            DefaultExt = ".png",
            FileName = $"{baseName}_atlas_{layout.Width}x{layout.Height}.png"
        };
        if (dialog.ShowDialog() != true) return;

        var stride = layout.Width * 4;
        var bgra = new byte[stride * layout.Height];
        for (var i = 0; i < pictures.Count; i++)
        {
            var picture = pictures[i];
            var pictureStride = picture.PixelWidth * 4;
            var pixels = new byte[pictureStride * picture.PixelHeight];
            picture.CopyPixels(pixels, pictureStride, 0);

            var left = i % layout.Columns * cellWidth;
            var top = i / layout.Columns * cellHeight;
            for (var y = 0; y < picture.PixelHeight; y++)
            {
                Buffer.BlockCopy(pixels, y * pictureStride, bgra, (top + y) * stride + left * 4, pictureStride);
            }
        }

        var atlas = BitmapSource.Create(layout.Width, layout.Height, 96, 96, PixelFormats.Bgra32, null, bgra, stride);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(atlas));
        try
        {
            using var file = File.Create(dialog.FileName);
            encoder.Save(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show($"Could not save the atlas: {ex.Message}", "Save atlas as PNG", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        PixelEditor.StatusText = $"Saved atlas of {pictures.Count} {noun}, {layout.Columns}x{layout.Rows} cells of {cellWidth}x{cellHeight}, {layout.Width}x{layout.Height} px, to \"{Path.GetFileName(dialog.FileName)}\".";
    }

    /// <summary>
    /// Sets (or clears) the "never delete" lock on one asset — driven by the padlock icon on its tree row.
    /// The reserved blank has nothing to lock (it's already permanently undeletable) so it's silently ignored.
    /// </summary>
    public void SetAssetLock(Guid assetId, bool locked)
    {
        var asset = _project.Assets.FirstOrDefault(a => a.Id == assetId);
        if (asset is null || asset.IsReservedBlank || asset.IsLocked == locked) return;

        asset.IsLocked = locked;
        if (Tree.FindLeafNode(assetId) is { } node) node.IsLocked = locked;
        HasUnsavedChanges = true;
        PixelEditor.StatusText = locked ? $"Locked '{asset.Name}'." : $"Unlocked '{asset.Name}'.";
    }

    /// <summary>
    /// Toggles whether this one Sprite4Bpp/Sprite8Bpp sub-folder sprite shows in the Map Editor's sprite
    /// palette, driven by the checkbox on its tree row (see <see cref="TreeNodeViewModel.CanBeMapRepresentative"/>).
    /// Independent per asset, no exclusivity with sibling sprites in the same sub-folder, so several
    /// different enemies/objects can each have their own icon frame flagged in one shared bank. No-op for
    /// anything that isn't a Sprite4Bpp/Sprite8Bpp sub-folder leaf.
    /// </summary>
    public void SetMapRepresentative(Guid assetId, bool show)
    {
        var asset = _project.Assets.FirstOrDefault(a => a.Id == assetId);
        if (asset is null || !asset.Category.IsSprite() || asset.FolderPath == asset.Category.ToFolderPath() || asset.IsMapRepresentative == show) return;

        asset.IsMapRepresentative = show;
        if (Tree.FindLeafNode(assetId) is { } node) node.IsMapRepresentative = show;
        HasUnsavedChanges = true;
        PixelEditor.StatusText = show
            ? $"'{asset.Name}' now shows in the Map Editor's sprite palette."
            : $"'{asset.Name}' no longer shows in the Map Editor's sprite palette.";
    }

    /// <summary>Bulk show/hide from the tree's right-click menu — whatever's currently multi-selected (Ctrl/Shift-click), or else the single last-clicked asset node. Targets outside a Sprite4Bpp/Sprite8Bpp sub-folder are skipped.</summary>
    public void SetMapRepresentativeOnSelectedAssets(bool show)
    {
        var targetIds = Tree.GetMultiSelectedAssetIds();
        if (targetIds.Count == 0 && Tree.SelectedNode is { IsFolder: false, AssetId: { } singleId })
        {
            targetIds = [singleId];
        }
        if (targetIds.Count == 0) return;

        var changed = 0;
        foreach (var id in targetIds)
        {
            var asset = _project.Assets.FirstOrDefault(a => a.Id == id);
            if (asset is null || !asset.Category.IsSprite() || asset.FolderPath == asset.Category.ToFolderPath() || asset.IsMapRepresentative == show) continue;
            asset.IsMapRepresentative = show;
            if (Tree.FindLeafNode(id) is { } node) node.IsMapRepresentative = show;
            changed++;
        }

        if (changed == 0) return;
        HasUnsavedChanges = true;
        PixelEditor.StatusText = show
            ? $"{changed} sprite(s) now show in the Map Editor's sprite palette."
            : $"{changed} sprite(s) no longer show in the Map Editor's sprite palette.";
    }

    /// <summary>
    /// Bulk lock/unlock from the tree's right-click menu — whatever's currently multi-selected (Ctrl/Shift-
    /// click), or else the single last-clicked asset node. Reserved-blank rows in the set are skipped.
    /// </summary>
    public void SetLockOnSelectedAssets(bool locked)
    {
        var targetIds = Tree.GetMultiSelectedAssetIds();
        if (targetIds.Count == 0 && Tree.SelectedNode is { IsFolder: false, AssetId: { } singleId })
        {
            targetIds = [singleId];
        }
        if (targetIds.Count == 0) return;

        var changed = 0;
        foreach (var id in targetIds)
        {
            var asset = _project.Assets.FirstOrDefault(a => a.Id == id);
            if (asset is null || asset.IsReservedBlank || asset.IsLocked == locked) continue;
            asset.IsLocked = locked;
            if (Tree.FindLeafNode(id) is { } node) node.IsLocked = locked;
            changed++;
        }

        if (changed == 0) return;
        HasUnsavedChanges = true;
        PixelEditor.StatusText = locked
            ? $"Locked {changed} tile(s)/sprite(s)."
            : $"Unlocked {changed} tile(s)/sprite(s).";
    }

    /// <summary>
    /// Lock or unlock every non-blank asset directly in the given folder (right-click "Lock all" /
    /// "Unlock all"). For a category root, only the root-folder assets (not sub-folders); for a
    /// sub-folder, only that sub-folder's own assets.
    /// </summary>
    public void SetLockOnFolder(TreeNodeViewModel folderNode, bool locked)
    {
        if (!folderNode.IsFolder || folderNode.Category is not { } category || folderNode.FolderPath is not { } folderPath) return;

        var targets = _project.Assets
            .Where(a => a.Category == category && a.FolderPath == folderPath && !a.IsReservedBlank)
            .ToList();

        var changed = 0;
        foreach (var asset in targets)
        {
            if (asset.IsLocked == locked) continue;
            asset.IsLocked = locked;
            if (Tree.FindLeafNode(asset.Id) is { } node) node.IsLocked = locked;
            changed++;
        }

        if (changed == 0) return;
        HasUnsavedChanges = true;
        PixelEditor.StatusText = locked
            ? $"Locked {changed} tile(s)/sprite(s) in '{folderNode.Name}'."
            : $"Unlocked {changed} tile(s)/sprite(s) in '{folderNode.Name}'.";
    }

    /// <summary>Forgets what a Tile4Bpp sub-folder animates, leaving its frame tiles in place.</summary>
    public void ClearTileAnimationTarget(string folderPath)
    {
        if (!TileAnimationService.ClearTarget(_project, folderPath)) return;
        HasUnsavedChanges = true;
        PixelEditor.StatusText = $"Cleared the animation target of '{folderPath}'. Its tiles are left alone.";
    }

    /// <summary>Points a Tile4Bpp sub-folder's frames at every tile of one metatile: one frame = that many tiles. See ZxNext.Core.Model.TileAnimation.</summary>
    public void SetTileAnimationTarget(string folderPath, Metatile metatile) =>
        ReportTileAnimationTarget(folderPath, TileAnimationService.SetTargetFromMetatile(_project, folderPath, metatile), $"metatile '{metatile.Name}'");

    /// <summary>Points a Tile4Bpp sub-folder's frames at ONE tile: one frame = one 32-byte tile.</summary>
    public void SetTileAnimationTarget(string folderPath, GraphicsAsset tile) =>
        ReportTileAnimationTarget(folderPath, TileAnimationService.SetTargetFromTile(_project, folderPath, tile), $"tile '{tile.Name}'");

    /// <summary>
    /// Shared tail of both setters: the status line reports the resulting frame maths plus whatever
    /// TileAnimationService found wrong with the bank (an incomplete trailing frame, a frame tile in the
    /// wrong palette slot, targets that are not consecutive), since those are exactly the mistakes that
    /// otherwise only show up as a broken animation on real hardware.
    /// </summary>
    private void ReportTileAnimationTarget(string folderPath, TileAnimation animation, string targetLabel)
    {
        HasUnsavedChanges = true;
        var palette = TileBankPalette.Align(_project, folderPath, []);
        if (palette.MovedTiles > 0) OnSelectionChanged();
        var info = TileAnimationService.Describe(_project, animation);
        var head = $"'{folderPath}' animates {targetLabel}: {info.FrameSize} tile(s)/frame, {info.FrameCount} frame(s), {info.FrameSize * 32} bytes per frame.";
        if (palette.MovedTiles > 0) head += $" {palette.MovedTiles} tile(s) moved so that all of them share one palette.";
        if (palette.Error is { } error) head += " " + error;
        PixelEditor.StatusText = info.Problems.Count == 0 ? head : head + " " + string.Join(" ", info.Problems);
    }

    /// <summary>After a tile moved into a Tile4Bpp sub-folder: puts the folder into one palette. Out: text for the status line.</summary>
    private string AlignFolderPalette(GraphicsAsset asset, string folderPath)
    {
        if (!asset.Category.IsRawTileBankFolder(folderPath)) return "";
        var palette = TileBankPalette.Align(_project, folderPath, []);
        if (palette.MovedTiles > 0) OnSelectionChanged();
        return palette.Error is { } error ? " " + error : "";
    }

    private int _bankTileMovesSeen;

    /// <summary>Tiles that moved to another palette have new pixel indices, so earlier undo entries are dropped.</summary>
    private void DropStaleUndo()
    {
        if (_bankTileMovesSeen == _project.BankTileMoves) return;
        _bankTileMovesSeen = _project.BankTileMoves;
        _undoStack.Clear();
    }

    /// <summary>Toggles the Layer2 priority flag on one Tile8Bpp tile — driven by the green up-arrow on its tree row.</summary>
    public void SetAssetPriority(Guid assetId, bool priority)
    {
        var asset = _project.Assets.FirstOrDefault(a => a.Id == assetId);
        if (asset is not { Category: AssetCategory.Tile8Bpp, IsReservedBlank: false }) return;
        ApplyPriority([asset], priority);
    }

    /// <summary>Bulk priority toggle from the tree's right-click menu — the current multi-selection, or the single clicked node. Non-Tile8Bpp and reserved-blank rows in the set are skipped.</summary>
    public void SetPriorityOnSelectedAssets(bool priority)
    {
        var targetIds = Tree.GetMultiSelectedAssetIds();
        if (targetIds.Count == 0 && Tree.SelectedNode is { IsFolder: false, AssetId: { } singleId })
        {
            targetIds = [singleId];
        }

        var assets = targetIds
            .Select(id => _project.Assets.FirstOrDefault(a => a.Id == id))
            .Where(a => a is { Category: AssetCategory.Tile8Bpp, IsReservedBlank: false })
            .Select(a => a!)
            .ToList();
        if (assets.Count == 0) return;
        ApplyPriority(assets, priority);
    }

    /// <summary>
    /// Shared core for <see cref="SetAssetPriority"/> / <see cref="SetPriorityOnSelectedAssets"/>. Tries the
    /// palette twin allocation + pixel remap (<see cref="PriorityColorService.TrySetPriority"/>); on a
    /// folder-palette overflow, offers to compact the affected folder palette(s) and retry once, then
    /// gives up with a clear message. A palette rebuild always happens on success, so the undo stack is
    /// cleared (same rule as every other shared-palette mutation).
    /// </summary>
    private void ApplyPriority(IReadOnlyList<GraphicsAsset> assets, bool priority)
    {
        var pending = assets.Where(a => a.IsPriority != priority).ToList();
        if (pending.Count == 0) return;

        if (!PriorityColorService.TrySetPriority(_project, pending, priority))
        {
            var shortfall = PriorityColorService.ShortfallFor(_project, pending, priority);
            var retry = MessageBox.Show(
                $"Setting {pending.Count} tile(s) to priority needs {shortfall} more palette colour(s) than the folder has free.\n\n" +
                "Optimize the folder palette(s) now (drop colours nothing uses any more) and try again?",
                "Palette full", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (retry != MessageBoxResult.Yes) return;

            foreach (var folderPath in pending.Select(a => a.FolderPath).Distinct())
            {
                _project.CompactFlatPalette(AssetCategory.Tile8Bpp, folderPath);
            }
            _undoStack.Clear();

            if (!PriorityColorService.TrySetPriority(_project, pending, priority))
            {
                OnSelectionChanged();
                ScrollableMessageWindow.Show(
                    $"Still {PriorityColorService.ShortfallFor(_project, pending, priority)} colour(s) short after optimizing. " +
                    "Re-quantize this folder with fewer colours first, then try again.",
                    "Palette full", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        foreach (var a in pending)
        {
            if (Tree.FindLeafNode(a.Id) is { } node) node.IsPriority = a.IsPriority;
        }

        _undoStack.Clear();
        OnSelectionChanged(); // the folder palette object was replaced by compaction — re-fetch the palette strip and re-render
        HasUnsavedChanges = true;
        PixelEditor.StatusText = priority
            ? $"{pending.Count} tile(s) set to priority (drawn on top of every layer on Layer2)."
            : $"{pending.Count} tile(s) back to normal (no priority).";
    }

    /// <summary>
    /// Permanently deletes a user-created sub-folder and every tile/sprite in it. Afterward, whatever the
    /// category's colours live in is compacted, NOT removed — the root and any other sub-folder may still
    /// be using it: the shared flat palette (see <see cref="AssetCategoryExtensions.SharesPaletteAcrossFolders"/>)
    /// for Sprite8Bpp/Tile8Bpp, or the category's <see cref="AssetCategoryExtensions.UsesPaletteBank"/>
    /// bank for Sprite4Bpp/Tile4Bpp. Not undoable — unlike single-asset delete, a folder can hold many
    /// assets, and safely snapshotting all of that just for undo isn't worth the complexity for a rare,
    /// deliberate, explicitly-confirmed action (same call already made for bulk category re-quantize).
    /// </summary>
    public void DeleteFolder(TreeNodeViewModel folderNode)
    {
        if (!folderNode.IsFolder || folderNode.IsCategoryRoot) return;
        if (folderNode.Category is not { } category || folderNode.FolderPath is not { } folderPath) return;

        var affected = _project.Assets.Where(a => a.FolderPath == folderPath).ToList();

        var blockingReasons = affected
            .Select(asset => ReferenceIntegrityService.CanDeleteAsset(_project, asset))
            .Where(check => !check.CanDelete)
            .Select(check => check.BlockingReason!)
            .ToList();
        if (blockingReasons.Count > 0)
        {
            ScrollableMessageWindow.Show(string.Join("\n", blockingReasons), "Cannot delete folder", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var message = affected.Count == 0
            ? $"Delete empty folder \"{folderNode.Name}\"?"
            : $"Delete folder \"{folderNode.Name}\" and its {affected.Count} tile(s)/sprite(s)? This cannot be undone.";
        if (ScrollableMessageWindow.Show(message, "Delete folder", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        foreach (var asset in affected) _project.RemoveAsset(asset.Id);
        if (category.UsesPaletteBank()) _project.CompactPaletteBank(category);
        else _project.CompactFlatPalette(category, folderPath);
        Tree.RemoveFolderNode(folderNode);
        _undoStack.Clear();

        HasUnsavedChanges = true;
        PixelEditor.StatusText = affected.Count == 0
            ? $"Deleted empty folder \"{folderNode.Name}\"."
            : $"Deleted folder \"{folderNode.Name}\" and {affected.Count} tile(s)/sprite(s).";
    }

    /// <summary>
    /// Permanently deletes a source image from the library. If any tiles/sprites were placed
    /// from it, warns and deletes those too (they'd otherwise be orphaned — re-quantize/re-crop
    /// needs the source that no longer exists). Not undoable, for the same reason as
    /// <see cref="DeleteFolder"/>.
    /// </summary>
    public void DeleteSourceImage(Guid sourceImageId)
    {
        var source = _project.SourceImages.FirstOrDefault(s => s.Id == sourceImageId);
        if (source is null) return;

        var affected = _project.Assets.Where(a => a.SourceImageId == sourceImageId).ToList();

        var blockingReasons = affected
            .Select(asset => ReferenceIntegrityService.CanDeleteAsset(_project, asset))
            .Where(check => !check.CanDelete)
            .Select(check => check.BlockingReason!)
            .ToList();
        if (blockingReasons.Count > 0)
        {
            ScrollableMessageWindow.Show(string.Join("\n", blockingReasons), "Cannot delete source image", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var message = affected.Count == 0
            ? $"Delete source image \"{source.FileName}\"?"
            : $"Delete source image \"{source.FileName}\"? This will also delete the {affected.Count} tile(s)/sprite(s) placed from it. This cannot be undone.";
        if (ScrollableMessageWindow.Show(message, "Delete source image", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        var affectedFlatFolders = new HashSet<(AssetCategory Category, string FolderPath)>();
        var affectedBankCategories = new HashSet<AssetCategory>();
        foreach (var asset in affected)
        {
            _project.RemoveAsset(asset.Id);
            Tree.RemoveAssetNode(asset.Id, _project);
            if (asset.Category.UsesPaletteBank()) affectedBankCategories.Add(asset.Category);
            else affectedFlatFolders.Add((asset.Category, asset.FolderPath));
        }

        foreach (var (category, folderPath) in affectedFlatFolders)
        {
            _project.CompactFlatPalette(category, folderPath);
        }

        // Mirrors the single-asset delete path (see DeleteSelectedCommand) — CompactPaletteBank is the
        // ONLY thing that ever frees a 4bpp bank slot orphaned by the last asset using it, and this
        // cascading delete had been skipping it entirely, leaving a dead, still-"Optimize"-able,
        // save/reload-surviving palette slot behind for a folder with zero real assets left in it.
        foreach (var category in affectedBankCategories)
        {
            _project.CompactPaletteBank(category);
        }

        _project.SourceImages.Remove(source);
        SourceImages.RemoveById(sourceImageId);
        _undoStack.Clear();
        if (affectedFlatFolders.Count > 0 || affectedBankCategories.Count > 0) RefreshSelectedAssetRender();

        HasUnsavedChanges = true;
        PixelEditor.StatusText = affected.Count == 0
            ? $"Deleted source image \"{source.FileName}\"."
            : $"Deleted source image \"{source.FileName}\" and {affected.Count} tile(s)/sprite(s) placed from it.";
    }

    /// <summary>
    /// Source Images "Reload from disk". In: a source image id. Re-reads its original file (asks for it
    /// when the location is unknown), errors if the file is gone or a region made from it no longer fits,
    /// otherwise swaps the picture in and re-quantizes every asset made from it with its own dither/stretch.
    /// Out: the asset list is updated; assets whose new colours don't fit keep their old pixels and are named.
    /// </summary>
    public async Task ReloadSourceImageAsync(Guid sourceImageId)
    {
        var index = _project.SourceImages.FindIndex(s => s.Id == sourceImageId);
        if (index < 0) return;
        var source = _project.SourceImages[index];

        var path = source.OriginalPath;
        if (path is null)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = $"Where is \"{source.FileName}\" on disk?",
                Filter = "Images (*.png;*.bmp;*.jpg;*.jpeg)|*.png;*.bmp;*.jpg;*.jpeg",
                FileName = source.FileName
            };
            if (dialog.ShowDialog() != true) return;
            path = dialog.FileName;
        }

        if (!File.Exists(path))
        {
            MessageBox.Show($"Can't reload \"{source.FileName}\": the file no longer exists.\n\n{path}", "Reload from disk", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        await SwapSourceFileAsync(index, path, isReplace: false);
    }

    /// <summary>
    /// Source Images "Replace image...". In: a source image id. Asks for another file, warns when its size differs,
    /// then swaps it in like a reload; the row takes the new file's name and "Reload from disk" follows the new file.
    /// </summary>
    public async Task ReplaceSourceImageAsync(Guid sourceImageId)
    {
        var index = _project.SourceImages.FindIndex(s => s.Id == sourceImageId);
        if (index < 0) return;

        var settings = AppSettingsStore.Load();
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"Replace \"{_project.SourceImages[index].FileName}\" with",
            Filter = "Images (*.png;*.bmp;*.jpg;*.jpeg)|*.png;*.bmp;*.jpg;*.jpeg",
            InitialDirectory = settings.LastImportDirectory ?? ""
        };
        if (dialog.ShowDialog() != true) return;
        settings.LastImportDirectory = Path.GetDirectoryName(dialog.FileName);
        AppSettingsStore.Save(settings);

        await SwapSourceFileAsync(index, dialog.FileName, isReplace: true);
    }

    /// <summary>
    /// In: index of a source image, the file to read, isReplace true for "Replace image..." (size warning, new name).
    /// Swaps the picture in and re-quantizes every asset made from it. Nothing changes on an error or a "No".
    /// </summary>
    private async Task SwapSourceFileAsync(int index, string path, bool isReplace)
    {
        var source = _project.SourceImages[index];
        var sourceImageId = source.Id;
        var title = isReplace ? "Replace image" : "Reload from disk";
        var verb = isReplace ? "replace" : "reload";

        // Snapshot copy: the project keeps exactly this version until the next reload, like an import.
        var copyDir = Path.Combine(Path.GetTempPath(), "ZxNextGraphicsConverter", Guid.NewGuid().ToString("N"));
        var copyPath = Path.Combine(copyDir, Path.GetFileName(path));
        DecodedImage decoded = null!;
        try
        {
            await RunBusyAsync($"Reading {Path.GetFileName(path)}...", async _ => decoded = await Task.Run(() =>
            {
                Directory.CreateDirectory(copyDir);
                File.Copy(path, copyPath, overwrite: true);
                return _decoder.Decode(copyPath);
            }));
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Can't {verb} \"{source.FileName}\": {ex.Message}", title, MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var affected = _project.Assets.Where(a => a.SourceImageId == sourceImageId).OrderBy(a => a.SortIndex).ToList();
        var outside = affected
            .Where(a => a.SourceOffsetX + (a.Category.IsLayer2() ? a.SourceCropWidth : a.Width) > decoded.Width
                     || a.SourceOffsetY + (a.Category.IsLayer2() ? a.SourceCropHeight : a.Height) > decoded.Height)
            .Select(a => a.Name)
            .ToList();
        if (outside.Count > 0)
        {
            ScrollableMessageWindow.Show(
                $"Can't {verb} \"{source.FileName}\": the {(isReplace ? "new picture" : "file on disk")} is {decoded.Width}x{decoded.Height}, and these assets were cut from outside it:\n{string.Join(", ", outside)}\n\nNothing was changed.",
                title, MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        if (isReplace && (decoded.Width != source.Width || decoded.Height != source.Height) &&
            MessageBox.Show(
                $"The sizes are different.\n\n\"{source.FileName}\": {source.Width}x{source.Height}\n\"{Path.GetFileName(path)}\": {decoded.Width}x{decoded.Height}\n\n" +
                $"{affected.Count} asset(s) made from it will be cut from the same positions, counted from the top-left corner. Replace anyway?",
                title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        var reloaded = new SourceImage
        {
            Id = source.Id,
            FileName = isReplace ? Path.GetFileNameWithoutExtension(path) : source.FileName,
            FilePath = copyPath,
            Width = decoded.Width,
            Height = decoded.Height,
            OriginalPath = Path.GetFullPath(path)
        };
        var wasPreviewed = _previewedSourceId == sourceImageId; // OnSelectionChanged below forgets it
        _project.SourceImages[index] = reloaded;
        SourceImages.ReplaceModel(reloaded, decoded.Rgba32);

        var failed = new List<string>();
        await RunBusyAsync($"{title}...", async progress =>
        {
            var batch = await Task.Run(() => ReQuantizeBatch(affected, a => a.DitherMode, a => a.StretchMode, progress));
            failed.AddRange(batch.Failed.Select(f => f.Asset.Name));
            foreach (var (oldId, newAsset) in batch.Replaced) Tree.ReplaceAssetNode(oldId, newAsset, _project);
        });

        _undoStack.Clear();
        OnSelectionChanged();
        if (wasPreviewed && SourceImages.Images.FirstOrDefault(i => i.Model.Id == sourceImageId) is { } row) ShowSourceImagePreview(row);
        HasUnsavedChanges = true;

        var done = isReplace ? $"Replaced \"{source.FileName}\" with \"{reloaded.FileName}\"" : $"Reloaded \"{source.FileName}\" from disk";
        PixelEditor.StatusText = failed.Count == 0
            ? $"{done}: {affected.Count} asset(s) re-quantized."
            : $"{done}: {affected.Count - failed.Count} asset(s) re-quantized; {failed.Count} kept their old picture (colours don't fit): {string.Join(", ", failed)}.";
    }

    /// <summary>Called (from code-behind, which owns the picker dialog) after the user confirms a new colour for a palette slot in the Next-colour picker — a single, deliberate, infrequent action (not a live-drag callback), never called more than once per dialog confirm. Mutates the shared palette object in place, so re-renders every tile/sprite using it right away, both the big preview and every one of their tree thumbnails (see RefreshThumbnailsSharingPalette) — cheap even for a full 256-asset category (each render is a handful of pixels), so this stays synchronous rather than needing a background pass.</summary>
    public void SetPaletteColor(int index, NextColor newColor)
    {
        if (PaletteStrip.CurrentPalette is not { } palette) return;

        var previous = palette.Slots[index];
        // The picker only ever yields a plain RGB colour; keep whatever priority flag this slot already
        // carries (a priority Tile8Bpp twin) so editing its colour doesn't silently demote it.
        palette.SetAt(index, newColor with { Priority = previous?.Priority ?? false });

        DropStaleUndo();
        _undoStack.Push(() =>
        {
            palette.SetAt(index, previous);
            PaletteStrip.RefreshSwatches();
            RefreshSelectedAssetRender();
            RefreshThumbnailsSharingPalette();
        });

        PaletteStrip.RefreshSwatches();
        RefreshSelectedAssetRender();
        RefreshThumbnailsSharingPalette();
        HasUnsavedChanges = true;
        PixelEditor.StatusText = $"Palette colour {index} changed — every tile/sprite using this palette updates live.";
    }

    private void RefreshSelectedAssetRender()
    {
        if (_selectedAsset is null) return;
        var rendered = NextBitmapRenderer.Render(_selectedAsset, _project);
        if (!ImageViewer.IsSourcePreview) ImageViewer.Bitmap = rendered; // a source preview stays until the user goes back to the asset
        PixelEditor.Bitmap = rendered;
        // Same bitmap, no extra render cost — keeps the tree row's thumbnail in sync with pixel edits.
        if (Tree.FindLeafNode(_selectedAsset.Id) is { } node) node.Thumbnail = rendered;
    }

    /// <summary>
    /// A palette edit (SetPaletteColor) affects every asset sharing that exact palette — the whole 4bpp
    /// bank SLOT (not just the selected asset's own tile/sprite) or, for a flat category, the whole
    /// folder — not just <see cref="_selectedAsset"/>. Without this, every OTHER affected asset's tree
    /// thumbnail silently kept showing its pre-edit colours until something else happened to re-render it
    /// (selecting it, or a project reload) — much more noticeable now that thumbnails exist at all than
    /// it ever was for the big preview alone (which only ever showed the one selected asset anyway).
    /// </summary>
    private void RefreshThumbnailsSharingPalette()
    {
        if (_selectedAsset is not { } reference) return;
        var category = reference.Category;
        var affected = category.UsesPaletteBank()
            ? _project.Assets.Where(a => a.Category == category && a.PaletteSlotIndex == reference.PaletteSlotIndex)
            : _project.Assets.Where(a => a.Category == category && a.FolderPath == reference.FolderPath);

        foreach (var asset in affected)
        {
            if (Tree.FindLeafNode(asset.Id) is { } node) node.Thumbnail = NextBitmapRenderer.Render(asset, _project);
        }
    }

    /// <summary>
    /// Drag-and-drop from the tree: drop <paramref name="draggedAssetId"/> immediately before/after
    /// <paramref name="targetAssetId"/>. Within one folder this is a plain reorder (permutes existing
    /// SortIndex values). Across two folders of a shared-palette category (Sprite4Bpp / Sprite8Bpp /
    /// Tile8Bpp) it also MOVES the asset into the target's folder — the palette is shared so no re-quantize
    /// is needed, just a FolderPath change and a category-wide SortIndex renumber. A cross-folder move that
    /// would take a currently-referenced asset out of the root shows a blocking message. No-op (silently)
    /// on any other invalid combination.
    /// </summary>
    public void ReorderAsset(Guid draggedAssetId, Guid targetAssetId, bool insertAfter)
    {
        if (draggedAssetId == targetAssetId) return;
        var dragged = _project.Assets.FirstOrDefault(a => a.Id == draggedAssetId);
        var target = _project.Assets.FirstOrDefault(a => a.Id == targetAssetId);
        if (dragged is null || target is null) return;
        if (dragged.IsReservedBlank) return; // must always stay first
        if (dragged.Category != target.Category) return;
        if (target.IsReservedBlank && !insertAfter) return; // would bump it out of the first slot

        if (dragged.FolderPath != target.FolderPath)
        {
            if (!dragged.Category.SubfoldersShareOneExportRow()) return; // Layer2 sub-folder move = re-quantize, not offered here
            var check = ReferenceIntegrityService.CanMoveAssetToFolder(_project, dragged, target.FolderPath);
            if (!check.CanDelete)
            {
                MessageBox.Show(check.BlockingReason, "Can't move", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (Tree.MoveAssetToFolder(draggedAssetId, target.FolderPath, _project, targetAssetId, insertAfter))
            {
                HasUnsavedChanges = true;
                PixelEditor.StatusText = $"Moved {dragged.Name} to {target.FolderPath}.{AlignFolderPalette(dragged, target.FolderPath)}";
            }
            return;
        }

        var draggedNode = Tree.FindLeafNode(draggedAssetId);
        var targetNode = Tree.FindLeafNode(targetAssetId);
        if (draggedNode is null || targetNode is null) return;

        var parent = Tree.MoveLeafNode(draggedNode, targetNode, insertAfter);
        if (parent is null) return;

        var newOrder = parent.Children
            .Where(c => c.AssetId is not null)
            .Select(c => _project.Assets.First(a => a.Id == c.AssetId!.Value))
            .ToList();
        AssetReorderService.Reorder(newOrder);
        Tree.RefreshExportIndices(dragged.Category, _project);
        HasUnsavedChanges = true;
        PixelEditor.StatusText = $"Reordered {dragged.Name}.";
    }

    [RelayCommand]
    private async Task OpenRecentProject(string path)
    {
        if (!ConfirmDiscardUnsavedChanges()) return;
        await LoadProjectFromAsync(path);
    }

    [RelayCommand]
    private async Task SaveProject()
    {
        if (CurrentProjectPath is null)
        {
            PixelEditor.StatusText = "This project has no location yet — use File → Save Project As... first.";
            return;
        }
        await SaveToAsync(CurrentProjectPath);
    }

    /// <summary>
    /// True if the caller should proceed (New/Open/Close). If there are unsaved changes, asks
    /// Save/Don't Save/Cancel — saving in place when the project already has a location, or
    /// falling back to a plain discard-or-cancel prompt when it doesn't (no location to save to
    /// without opening a Save As dialog, which callers of this method don't have an owner window for).
    /// </summary>
    public bool ConfirmDiscardUnsavedChanges()
    {
        if (!HasUnsavedChanges) return true;

        if (CurrentProjectPath is not null)
        {
            var result = MessageBox.Show(
                "Save changes to the current project before continuing?",
                "Unsaved changes",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Warning);

            switch (result)
            {
                case MessageBoxResult.Yes:
                    SaveTo(CurrentProjectPath);
                    return true;
                case MessageBoxResult.No:
                    return true;
                default:
                    return false;
            }
        }

        var discard = MessageBox.Show(
            "This project has unsaved changes and no save location yet (use Save Project As first if you want to keep them). Continue and discard them?",
            "Unsaved changes",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        return discard == MessageBoxResult.Yes;
    }

    /// <summary>Creates a brand-new project directly at the given file path (name + location chosen by the user in the New Project dialog) and saves it immediately, so it always has a real location on disk. Always empty (no source images yet), so no busy indicator needed.</summary>
    public void CreateNewProject(string projectFilePath, int metatileGridSize)
    {
        _project = new ProjectState { MetatileGridSize = metatileGridSize };
        RebuildFromProject();
        SaveTo(projectFilePath);
    }

    /// <summary>Re-decodes every source image in the project, which can be slow for a project with many/large images — runs off the UI thread behind a busy indicator.</summary>
    public async Task LoadProjectFromAsync(string path)
    {
        var loadSucceeded = false;

        await RunBusyAsync("Opening project...", async progress =>
        {
            ProjectState loaded;
            try
            {
                loaded = await Task.Run(() => ProjectService.Load(path));
            }
            catch (Exception ex)
            {
                // A dialog, not just the status line: a failed open leaves an EMPTY app, and a one-line
                // message at the bottom edge reads exactly like "the project really was empty".
                PixelEditor.StatusText = $"Failed to open project at {path}: {ex.Message}";
                MessageBox.Show(
                    $"Could not open the project:\n\n{path}\n\n{ex.Message}\n\nThe file itself has not been changed.",
                    "Failed to open project", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            _project = loaded;
            CurrentProjectPath = path;
            ProjectTitle = Path.GetFileNameWithoutExtension(path);
            HasUnsavedChanges = false;
            RecentProjectsStore.AddRecent(path);
            RefreshRecentProjects();
            await RebuildFromProjectAsync(progress);
            PixelEditor.StatusText = $"Opened project from {path}.";
            loadSucceeded = true;
        });

        if (loadSucceeded && _project.LoadWarnings.Count > 0)
        {
            MessageBox.Show(
                string.Join("\n\n", _project.LoadWarnings),
                "Project opened with notes", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        if (loadSucceeded && _project.MetatileGridSize is null) MetatileGridSizeNeeded?.Invoke();
    }

    /// <summary>In: target path. Save As to another file is a copy: the copy must not export over the original's folder.</summary>
    private void ForgetExportFolderOnSaveAs(string path)
    {
        if (CurrentProjectPath is { } current
            && !string.Equals(Path.GetFullPath(current), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
        {
            _project.ExportDirectory = null;
        }
    }

    /// <summary>Explicit user-triggered save (Save / Save As), wrapped with a busy indicator since a project with many images can take a moment to write. The plain synchronous <see cref="SaveTo"/> below stays for internal call sites (New Project, the unsaved-changes discard prompt) where a project is either always empty or the operation is a rare "confirm before quitting" gate not worth the extra async plumbing.</summary>
    public async Task SaveToAsync(string path)
    {
        ForgetExportFolderOnSaveAs(path);
        await RunBusyAsync("Saving project...", async _ =>
        {
            try
            {
                await Task.Run(() => ProjectService.Save(_project, path));
            }
            catch (Exception ex)
            {
                PixelEditor.StatusText = $"Failed to save project to {path}: {ex.Message}";
                return;
            }

            CurrentProjectPath = path;
            ProjectTitle = Path.GetFileNameWithoutExtension(path);
            HasUnsavedChanges = false;
            RecentProjectsStore.AddRecent(path);
            RefreshRecentProjects();
            PixelEditor.StatusText = $"Project saved to {path}.";
        });
    }

    public void SaveTo(string path)
    {
        ForgetExportFolderOnSaveAs(path);
        try
        {
            ProjectService.Save(_project, path);
        }
        catch (Exception ex)
        {
            PixelEditor.StatusText = $"Failed to save project to {path}: {ex.Message}";
            return;
        }

        CurrentProjectPath = path;
        ProjectTitle = Path.GetFileNameWithoutExtension(path);
        HasUnsavedChanges = false;
        RecentProjectsStore.AddRecent(path);
        RefreshRecentProjects();
        PixelEditor.StatusText = $"Project saved to {path}.";
    }

    /// <summary>
    /// Computes the chunk/ASM plan for every folder (or, for Layer2, every image) that has assets,
    /// without writing anything to disk — used both to populate the Export dialog's initial preview
    /// (called with a plain "always 8KB" selector) and to regenerate the FINAL plan right before
    /// writing, once the user has picked a possibly-different chunk size per row in the dialog.
    /// </summary>
    public async Task<List<FolderExportResult>> PreviewExportAsync(Func<string, ExportChunkSize> chunkSizeForRow, Func<string, PixelExportOrder>? pixelOrderForRow = null)
    {
        List<FolderExportResult> results = [];
        await RunBusyAsync("Preparing export...", async _ => results = await Task.Run(() => ExportService.ExportAll(_project, chunkSizeForRow, pixelOrderForRow)));
        return results;
    }

    /// <summary>Every placed object, across every map, with no type assigned — shown as a heads-up banner in the Export dialog. See <see cref="ReferenceIntegrityService.FindUntypedObjects"/>.</summary>
    public List<ReferenceIntegrityService.UntypedObject> GetUntypedObjects() =>
        ReferenceIntegrityService.FindUntypedObjects(_project);

    /// <summary>
    /// Recomputes just ONE export row (by its RowKey) at a newly-picked chunk size — used for the
    /// Export dialog's live per-row preview when the user changes a ComboBox. Deliberately does NOT
    /// go through <see cref="PreviewExportAsync"/>/<see cref="ExportService.ExportAll"/> (which would
    /// re-pack every OTHER row too just to read one back out) — for a project with many folders or
    /// a large Layer2 image, that would mean redoing real work (byte packing, or Layer2's
    /// per-pixel hardware reordering) on every single ComboBox change instead of only for the row
    /// that actually changed. A shared-palette category's row (see
    /// <see cref="AssetCategoryExtensions.SharesPaletteAcrossFolders"/>) covers the whole category —
    /// its <paramref name="rowKey"/> is the category's own root path — so this sums the re-chunked size
    /// across every one of its folders (root + every sub-folder), each still packed independently.
    /// </summary>
    public (int ChunkCount, int DataBytes) RecomputeExportRow(string rowKey, ExportChunkSize size)
    {
        var chunkSizeBytes = size.ToByteBoundary();

        var layer2Asset = _project.Assets.FirstOrDefault(a => a.Category.IsLayer2() && a.Name == rowKey);
        if (layer2Asset is not null)
        {
            var result = Layer2Exporter.Export(layer2Asset, _project.GetOrCreateFolderPalette(layer2Asset.Category, layer2Asset.FolderPath), chunkSizeBytes);
            return (result.Chunks.Count, result.Chunks.Sum(c => c.Data.Length));
        }

        var sharedCategory = Enum.GetValues<AssetCategory>()
            .Cast<AssetCategory?>()
            .FirstOrDefault(c => c!.Value.SubfoldersShareOneExportRow() && c.Value.ToFolderPath() == rowKey);

        if (sharedCategory is { } category)
        {
            var perFolderResults = _project.Assets
                .Where(a => a.Category == category)
                .GroupBy(a => a.FolderPath)
                .Select(g => ExportService.ExportFolder(_project, g.Key, g.OrderBy(a => a.SortIndex).ToList(), chunkSizeBytes));
            return (perFolderResults.Sum(r => r.Chunks.Count), perFolderResults.Sum(r => r.Chunks.Sum(c => c.Data.Length)));
        }

        var assets = _project.Assets
            .Where(a => !a.Category.IsLayer2() && a.FolderPath == rowKey)
            .OrderBy(a => a.SortIndex)
            .ToList();
        if (assets.Count == 0) return (0, 0);

        var folderResult = ExportService.ExportFolder(_project, rowKey, assets, chunkSizeBytes);
        return (folderResult.Chunks.Count, folderResult.Chunks.Sum(c => c.Data.Length));
    }

    /// <summary>Writes the given (already-computed) export plan to disk — can be a lot of files for a big project, so it runs off the UI thread behind a busy indicator.</summary>
    public async Task WriteExportAsync(IReadOnlyList<FolderExportResult> results, string outputDirectory)
    {
        await RunBusyAsync("Exporting...", async _ =>
        {
            var exportSubfolders = AppSettingsStore.Load().ExportSubfolders ?? false;
            await Task.Run(() => ExportService.WriteToDisk(results, outputDirectory, exportSubfolders));
        });
    }

    /// <summary>Sub-folder structure isn't persisted separately — it's implied by folder-palette keys and asset FolderPaths, so reconstruct it before adding the leaf asset nodes.</summary>
    private void RebuildTreeAndFolders()
    {
        Tree.Reset();

        var folderPaths = new HashSet<string>();
        foreach (var path in _project.Sprite8BppFolderPalettes.Keys) folderPaths.Add(path);
        foreach (var path in _project.Tile8BppFolderPalettes.Keys) folderPaths.Add(path);
        foreach (var path in _project.Layer2_256x192FolderPalettes.Keys) folderPaths.Add(path);
        foreach (var path in _project.Layer2_320x256FolderPalettes.Keys) folderPaths.Add(path);
        foreach (var path in _project.Layer2_640x256x4FolderPalettes.Keys) folderPaths.Add(path);
        foreach (var asset in _project.Assets) folderPaths.Add(asset.FolderPath);
        foreach (var path in folderPaths.OrderBy(p => p, StringComparer.Ordinal)) Tree.EnsureFolderPath(path);

        // Adding in SortIndex order (not raw list order) is what makes a drag-reordered tree still look
        // reordered after a save/reload — Reorder only ever touches SortIndex, never _project.Assets'
        // own list order (see AssetReorderService's own doc comment), and AddAssetNode always just
        // appends to whichever folder it resolves to, in whatever order it's called.
        Tree.AddAssetNodes(_project.Assets.OrderBy(a => a.Category).ThenBy(a => a.SortIndex).ToList(), _project);
    }

    /// <summary>Id of the source image the viewer currently shows (see <see cref="ShowSourceImagePreview"/>), null while it shows the selected asset.</summary>
    private Guid? _previewedSourceId;

    /// <summary>In: a Source Images row that was clicked. Shows that whole picture in the viewer for a quick look; the selected asset, pixel editor and palette stay as they are.</summary>
    public void ShowSourceImagePreview(SourceImageViewModel image)
    {
        if (image.Thumbnail is null) return;
        _previewedSourceId = image.Model.Id;
        var users = _project.Assets.Count(a => a.SourceImageId == image.Model.Id);
        ImageViewer.Bitmap = image.Thumbnail;
        ImageViewer.SelectedAssetName = $"Source image: {image.FileName} ({image.Width}x{image.Height})";
        ImageViewer.UsageInfo = users == 0 ? "No asset is made from it." : $"{users} asset(s) made from it. Click an item in the project tree to see it again.";
        ImageViewer.IsSourcePreview = true;
    }

    /// <summary>Puts the selected asset back into the viewer after a source preview (a click in the tree or the pixel editor). No-op otherwise; leaves the undo stack alone.</summary>
    public void RestoreAssetPreview()
    {
        if (!ImageViewer.IsSourcePreview) return;
        _previewedSourceId = null;
        ImageViewer.IsSourcePreview = false;
        ImageViewer.Bitmap = _selectedAsset is null ? null : PixelEditor.Bitmap;
        ImageViewer.SelectedAssetName = _selectedAsset?.Name ?? ImageViewerViewModel.NoSelection;
        ImageViewer.UsageInfo = _selectedAsset is null ? null : ComputeUsageInfo(_selectedAsset);
    }

    private void ResetEditorsAfterProjectChange()
    {
        _previewedSourceId = null;
        ImageViewer.IsSourcePreview = false;
        _selectedAsset = null;
        _undoStack.Clear();
        ImageViewer.Bitmap = null;
        ImageViewer.SelectedAssetName = ImageViewerViewModel.NoSelection;
        ImageViewer.UsageInfo = null;
        PixelEditor.Bitmap = null;
        PixelEditor.AssetWidth = 0;
        PixelEditor.AssetHeight = 0;
        PaletteStrip.Clear();
    }

    /// <summary>
    /// Read-only "where is this actually used" summary for the Image Viewer panel — a tile's usage is
    /// two hops (tile → metatiles containing it → maps placing one of those), a sprite's is one hop
    /// (sprite → maps placing it directly). Null for Layer2 categories: those are exported as whole
    /// standalone images, never placed via a metatile/map grid, so "usage" has no meaning for them.
    /// Deliberately informational only — see <see cref="ImageViewerViewModel.UsageInfo"/>'s own doc comment
    /// for why this is never used to gate or drive a delete decision (unlike the metatile "unused" check).
    /// </summary>
    private string? ComputeUsageInfo(GraphicsAsset asset)
    {
        if (asset.Category is AssetCategory.Sprite4Bpp or AssetCategory.Sprite8Bpp)
        {
            var mapCount = ReferenceIntegrityService.FindMapsReferencingSprite(_project, asset.Id).Count;
            return mapCount == 0 ? "Not placed on any map." : $"Placed on {mapCount} map(s).";
        }

        if (asset.Category is AssetCategory.Tile4Bpp or AssetCategory.Tile8Bpp)
        {
            var metatiles = ReferenceIntegrityService.FindMetatilesReferencingTile(_project, asset.Id);
            if (metatiles.Count == 0) return "Not used in any metatile.";

            var mapCount = metatiles
                .SelectMany(m => ReferenceIntegrityService.FindMapsReferencingMetatile(_project, m).Select(x => x.Map))
                .Distinct()
                .Count();
            return mapCount == 0
                ? $"Used in {metatiles.Count} metatile(s), not placed on any map."
                : $"Used in {metatiles.Count} metatile(s), {mapCount} map(s).";
        }

        return null;
    }

    /// <summary>Used only for a brand-new (always-empty) project — no images to decode, so no async/busy-indicator machinery is needed.</summary>
    private void RebuildFromProject()
    {
        RebuildTreeAndFolders();

        SourceImages.Images.Clear();
        for (var i = 0; i < _project.SourceImages.Count; i++)
        {
            _project.SourceImages[i] = SourceImages.AddExisting(_project.SourceImages[i], _decoder.Decode(_project.SourceImages[i].FilePath));
        }

        ResetEditorsAfterProjectChange();
    }

    /// <summary>Used when opening an existing project — decodes every source image off the UI thread, reporting progress, since that's the genuinely slow part for a project with many/large images.</summary>
    private async Task RebuildFromProjectAsync(IProgress<BusyProgress> progress)
    {
        RebuildTreeAndFolders();
        SourceImages.Images.Clear();

        var sources = _project.SourceImages.ToList();
        var decodedSources = await Task.Run(() =>
        {
            var results = new DecodedImage[sources.Count];
            var done = 0;
            try
            {
                Parallel.For(0, sources.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount - 1, 1, 4) }, i =>
                {
                    results[i] = _decoder.Decode(sources[i].FilePath);
                    var count = Interlocked.Increment(ref done);
                    progress.Report(new BusyProgress($"Decoding source image {count}/{sources.Count}...", count, sources.Count));
                });
            }
            catch (AggregateException ex)
            {
                throw ex.InnerExceptions[0]; // the decoder's own error, as without Parallel
            }
            return results;
        });

        for (var i = 0; i < sources.Count; i++) _project.SourceImages[i] = SourceImages.AddExisting(sources[i], decodedSources[i]);

        ResetEditorsAfterProjectChange();
    }

    private void RefreshRecentProjects()
    {
        RecentProjects.Clear();
        foreach (var path in RecentProjectsStore.Load()) RecentProjects.Add(path);
    }

    private void OnSelectionChanged()
    {
        _previewedSourceId = null;
        ImageViewer.IsSourcePreview = false;
        var node = Tree.SelectedNode;
        var asset = node?.AssetId is { } id ? _project.Assets.FirstOrDefault(a => a.Id == id) : null;
        _selectedAsset = asset;
        _undoStack.Clear();

        if (asset is not null)
        {
            var rendered = NextBitmapRenderer.Render(asset, _project);
            ImageViewer.Bitmap = rendered;
            ImageViewer.SelectedAssetName = asset.Name;
            ImageViewer.UsageInfo = ComputeUsageInfo(asset);

            PixelEditor.Bitmap = rendered;
            PixelEditor.AssetWidth = asset.Width;
            PixelEditor.AssetHeight = asset.Height;

            var usesBank = asset.Category.UsesPaletteBank();
            var palette = usesBank
                ? _project.BankFor(asset.Category).Slots[asset.PaletteSlotIndex]
                : _project.GetOrCreateFolderPalette(asset.Category, asset.FolderPath);
            var bank = usesBank ? _project.BankFor(asset.Category) : null;
            var usedColors = usesBank ? CountDistinctColorsUsed(asset, palette.TransparentIndex) : (int?)null;

            PaletteStrip.ShowPalette(
                palette,
                $"{asset.Category}, slot {asset.PaletteSlotIndex}, dither: {asset.DitherMode}, stretch: {asset.StretchMode}",
                usesBank,
                asset.PaletteSlotIndex,
                bank,
                usedColors);

            PixelEditor.StatusText = $"Editing {asset.Name} — pick a palette colour above, then click/drag on the pixels to paint.";
        }
        else if (node is { IsFolder: true, Category: { } category })
        {
            ImageViewer.Bitmap = null;
            ImageViewer.SelectedAssetName = ImageViewerViewModel.NoSelection;
            ImageViewer.UsageInfo = null;
            PixelEditor.Bitmap = null;
            PixelEditor.AssetWidth = 0;
            PixelEditor.AssetHeight = 0;

            if (category.UsesPaletteBank())
            {
                var bank = _project.BankFor(category);
                var usedPalettes = bank.Slots.Count;
                var totalColors = bank.Slots.Sum(slot => slot.Slots.Count(c => c is not null));
                PaletteStrip.ShowBank(bank, $"{category} — palette bank overview");
                PixelEditor.StatusText = $"{category}: {usedPalettes}/{PaletteBank.MaxSlots} palette(s) used, {totalColors} colour(s) total.{BankUsageNote(category, node.FolderPath)}";
            }
            else if (node.FolderPath is { } folderPath)
            {
                // GetOrCreateFolderPalette (not a raw dictionary lookup) so a Sprite8Bpp/Tile8Bpp
                // sub-folder correctly shows the CATEGORY's shared palette (see
                // AssetCategoryExtensions.SharesPaletteAcrossFolders) — including one already populated
                // by sibling folders, even if this particular sub-folder has no assets of its own yet.
                var palette = _project.GetOrCreateFolderPalette(category, folderPath);
                var usedColors = palette.Slots.Count(c => c is not null);
                if (usedColors == 0)
                {
                    PaletteStrip.Clear();
                    PixelEditor.StatusText = $"{node.Name}: no images placed yet — palette is empty.{BankUsageNote(category, folderPath)}";
                }
                else
                {
                    var capacity = category.FlatPaletteCapacity();
                    PaletteStrip.ShowPalette(palette, $"{node.Name} ({category}) — folder palette, {usedColors}/{capacity} colour(s) used", isFourBpp: false, paletteSlotIndex: 0);
                    PixelEditor.StatusText = $"{node.Name}: {usedColors}/{capacity} colour(s) used in this folder's palette.{BankUsageNote(category, folderPath)}";
                }
            }
        }
        else
        {
            ImageViewer.Bitmap = null;
            ImageViewer.SelectedAssetName = ImageViewerViewModel.NoSelection;
            ImageViewer.UsageInfo = null;
            PixelEditor.Bitmap = null;
            PixelEditor.AssetWidth = 0;
            PixelEditor.AssetHeight = 0;
            PaletteStrip.Clear();
            PixelEditor.StatusText = "Select a tile or sprite to edit its pixels.";
        }
    }

    /// <summary>How many distinct non-transparent palette indices a 4bpp asset's own pixels actually reference — its shared palette slot itself may hold more colours, added there by other tiles/sprites.</summary>
    private static int CountDistinctColorsUsed(GraphicsAsset asset, int transparentIndex)
    {
        var seen = new HashSet<int>();
        for (var y = 0; y < asset.Height; y++)
        {
            for (var x = 0; x < asset.Width; x++)
            {
                var index = AssetPixelEditor.GetPixelIndex(asset, x, y);
                if (index != transparentIndex) seen.Add(index);
            }
        }
        return seen.Count;
    }

    /// <summary>
    /// Appended to a sprite folder's status text: how many of the 16KB sprite pattern pool this ONE
    /// folder's own exported binary (root and each sub-folder are always separate standalone files, see
    /// AssetCategoryExtensions.SubfoldersShareOneExportRow) would use, not the whole category. Empty for
    /// every non-sprite category (SpriteBankCapacityBytes is null there).
    /// </summary>
    private string BankUsageNote(AssetCategory category, string? folderPath)
    {
        var capacity = category.SpriteBankCapacityBytes();
        if (capacity is null || folderPath is null) return "";

        var usedBytes = _project.Assets
            .Where(a => a.Category == category && a.FolderPath == folderPath)
            .Sum(a => a.PackedPixelData.Length);

        var overLimit = usedBytes > capacity ? " Over the 16KB bank limit, won't fit as one load." : "";
        return $" Bank usage: {usedBytes}/{capacity} byte(s).{overLimit}";
    }
}
