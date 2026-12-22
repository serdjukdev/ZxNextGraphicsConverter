using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZxNext.App.Rendering;
using ZxNext.App.Views;
using ZxNext.Core.Conversion;
using ZxNext.Core.Model;
using ZxNext.Core.Project;
using ZxNext.Core.Settings;

namespace ZxNext.App.ViewModels;

public record MetatileKindOption(MetatileKind Kind, string Label);

/// <summary>
/// Backs the modal Metatile Editor. Left side: a visual tile palette (click a tile, then click a draft
/// cell to paint it there) and the project-wide metatile library for the selected Kind (browse/delete,
/// both shown as rendered thumbnails, not just names). Right side: build a new metatile by painting each
/// cell of a GridSize x GridSize draft, with a large live preview. Every Create/Delete mutates
/// <see cref="ProjectState"/> directly and immediately — no separate "commit" step, matching every other
/// panel in this app.
/// </summary>
public partial class MetatileEditorViewModel : ObservableObject
{
    private readonly ProjectState _project;

    /// <summary>
    /// Memoizes per-tile decode work (see <see cref="TilePaletteItemViewModel"/>/<see cref="MetatileListItemViewModel"/>'s
    /// own doc comments) across every gallery rebuild in this modal session — RefreshMetatileList/RefreshTilePalette
    /// run after every Create/Update/Delete/reorder, and without this each rerun re-decoded every tile's
    /// raw pixels+palette from scratch, most visibly on a GridSize=1 project where the gallery can hold
    /// hundreds of trivial one-tile metatiles. Safe with no invalidation for the same reason
    /// <c>MapEditorViewModel</c>'s own identically-shaped cache is: this window never mutates a tile/sprite
    /// asset's own pixel data (only which tile a metatile cell references, or a metatile's own cells) —
    /// only ONE of Map Editor or Metatile Editor can ever be open at a time (both reached only via
    /// MainWindow's own buttons, both modal), so there's no cross-window staleness risk either.
    /// </summary>
    private readonly MapRenderCache _renderCache = new();

    public IReadOnlyList<MetatileKindOption> AvailableKinds { get; } =
    [
        new(MetatileKind.FourBpp, "4bpp (hardware Tilemap)"),
        new(MetatileKind.EightBpp, "8bpp (software Tile layer)")
    ];

    /// <summary>Set true by a successful Create or Delete — read once by the caller (MainWindow) after the dialog closes, to decide whether to mark the project as having unsaved changes.</summary>
    public bool HasChanges { get; private set; }

    /// <summary>Tile assets renamed via <see cref="RenameMetatile"/> (the GridSize=1 "renaming a metatile also renames its one tile" path) — same reason as <see cref="DeletedTileAssetIds"/> below: this window has no Project Tree of its own, so MainWindow re-reads these names into the tree once the dialog closes.</summary>
    public List<Guid> RenamedTileAssetIds { get; } = [];

    /// <summary>Tile assets removed via <see cref="DeleteUnderlyingTile"/> (the GridSize=1 "deleting a metatile really means deleting its one tile" path) — this window has no Project Tree of its own to keep in sync, so MainWindow reads this once the dialog closes and removes the matching tree nodes itself, the same way it already does for a tile deleted directly from the tree.</summary>
    public List<Guid> DeletedTileAssetIds { get; } = [];

    /// <summary>
    /// Raised by the gallery's "Replace image..." item. This window owns neither the project's source
    /// images nor the Project Tree, and replacing a metatile's picture needs both (it imports tiles), so
    /// the owner (MainWindow) runs it and calls <see cref="RefreshAfterExternalTileChange"/> afterwards.
    /// </summary>
    public event Action<Metatile>? ReplaceImageRequested;

    public void RequestReplaceImage(Metatile metatile) => ReplaceImageRequested?.Invoke(metatile);

    /// <summary>Raised by "Replace images of several...": the metatiles to offer and the one to start on. Run by the owner, like <see cref="ReplaceImageRequested"/>.</summary>
    public event Action<IReadOnlyList<Metatile>, Metatile>? ReplaceImagesRequested;

    public void RequestReplaceImages(IReadOnlyList<Metatile> metatiles, Metatile first) => ReplaceImagesRequested?.Invoke(metatiles, first);

    /// <summary>
    /// Called back once the owner has replaced a metatile's picture: existing tiles now hold different
    /// pixels (under the same ids) and some cells may point at brand-new tiles, so every cached render is
    /// stale, both lists have to be rebuilt, and the draft has to be re-read from the metatile it shows.
    /// </summary>
    public void RefreshAfterExternalTileChange()
    {
        HasChanges = true;
        _renderCache.Clear();

        var selectedId = SelectedMetatile?.Metatile.Id;
        RefreshTilePalette();
        RefreshMetatileList();

        // Re-selecting by id (the list items are rebuilt, so the old instance is gone) re-runs
        // OnSelectedMetatileChanged, which is what reloads the draft cells' tile references.
        SelectedMetatile = selectedId is { } id ? Metatiles.FirstOrDefault(m => m.Metatile.Id == id) : null;
    }

    [ObservableProperty]
    private MetatileKind selectedKind = MetatileKind.FourBpp;

    /// <summary>
    /// The whole project's fixed metatile size (see <see cref="ProjectState.MetatileGridSize"/>'s own doc
    /// comment) — no longer a per-metatile choice, so unlike every other Draft* property this is a
    /// plain read-only value, set once in the constructor. Normally already locked (New Project dialog, or
    /// MainWindow's once-per-legacy-project load-time prompt) by the time this ViewModel is constructed;
    /// the <c>?? 2</c> fallback below only actually applies for a legacy project whose load-time prompt got
    /// cancelled, so this editor can't null-reference even then (it'll just create metatiles at a size the
    /// project hasn't really committed to).
    /// </summary>
    public int DraftGridSize { get; }

    [ObservableProperty]
    private string draftName = "metatile";

    [ObservableProperty]
    private ObservableCollection<TilePaletteItemViewModel> tilePalette = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPaintModeActive))]
    private TilePaletteItemViewModel? selectedPaletteTile;

    /// <summary>True once a palette tile is selected — drives the "these cells are ready to be clicked" highlight on every draft cell, and the instructional banner above the grid.</summary>
    public bool IsPaintModeActive => SelectedPaletteTile is not null;

    [ObservableProperty]
    private ObservableCollection<MetatileListItemViewModel> metatiles = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditingExisting))]
    [NotifyPropertyChangedFor(nameof(CreateOrSaveButtonText))]
    private MetatileListItemViewModel? selectedMetatile;

    /// <summary>What the list shows as selected. Follows <see cref="SelectedMetatile"/>, but picking a tile clears only this: the metatile open on the right stays open, so the tile can be painted into it.</summary>
    [ObservableProperty]
    private MetatileListItemViewModel? listSelection;

    private bool _clearingListForTile;

    partial void OnListSelectionChanged(MetatileListItemViewModel? value)
    {
        if (!_clearingListForTile) SelectedMetatile = value;
    }

    /// <summary>True while an existing metatile is loaded into the draft — Create/Save writes back into this SAME metatile instead of making a new one (Update never changes its Kind, see MetatileService.Update; changing SelectedKind while editing clears SelectedMetatile via OnSelectedKindChanged, exiting edit mode rather than trying to switch the loaded metatile's Kind in place).</summary>
    public bool IsEditingExisting => SelectedMetatile is not null;

    public string CreateOrSaveButtonText => IsEditingExisting ? "Save Changes" : "Create Metatile";

    [ObservableProperty]
    private ObservableCollection<MetatileCellViewModel> draftCells = [];

    [ObservableProperty]
    private WriteableBitmap? draftPreview;

    [ObservableProperty]
    private bool isDraftValid;

    /// <summary>Totals line over the tile palette.</summary>
    [ObservableProperty]
    private string tileCountText = "";

    /// <summary>Totals line over the metatile list.</summary>
    [ObservableProperty]
    private string metatileCountText = "";

    /// <summary>Totals of the tiles in the selected metatiles, and the names of the unused ones.</summary>
    [ObservableProperty]
    private string selectedTilesText = "";

    [ObservableProperty]
    private string selectedTilesUnused = "";

    /// <summary>Totals of the selected metatiles, and the names of the unused ones.</summary>
    [ObservableProperty]
    private string selectedMetatilesText = "";

    [ObservableProperty]
    private string selectedMetatilesUnused = "";

    /// <summary>Totals of the metatiles with the picked tile, and the names of the unused ones.</summary>
    [ObservableProperty]
    private string pickedTileMetatilesText = "";

    [ObservableProperty]
    private string pickedTileMetatilesUnused = "";

    /// <summary>Metatiles selected in the list, as last reported by the window.</summary>
    private HashSet<Guid> _selectedMetatileIds = [];
    private HashSet<Guid> _usedMetatileIds = [];
    private HashSet<Guid> _usedTileIds = [];

    [ObservableProperty]
    private string? statusText;

    [ObservableProperty]
    private bool isStatusError;

    public MetatileEditorViewModel(ProjectState project)
    {
        _project = project;
        DraftGridSize = project.MetatileGridSize ?? 2;
        EnsureBlankForCurrentSelection();
        RefreshTilePalette();
        RefreshMetatileList();
        ResetDraft();

        // Reopen on the metatile last worked with, switching to its kind first.
        var lastId = AppSettingsStore.Load().LastSelectedMetatileId;
        if (project.Metatiles.FirstOrDefault(m => m.Id == lastId && m.GridSize == DraftGridSize) is { } last)
        {
            if (last.Kind != SelectedKind) SelectedKind = last.Kind;
            SelectedMetatile = Metatiles.FirstOrDefault(m => m.Metatile.Id == last.Id);
        }
    }

    partial void OnSelectedKindChanged(MetatileKind value)
    {
        SelectedPaletteTile = null;
        SelectedMetatile = null;
        EnsureBlankForCurrentSelection();
        RefreshTilePalette();
        RefreshMetatileList();
        ResetDraft();
    }

    /// <summary>
    /// Opening the editor on an empty Kind (for the project's one fixed GridSize) shows its reserved
    /// blank metatile right away, matching the same "always there, index 0" guarantee everywhere else —
    /// not deferred until the user happens to create their first real metatile of that Kind. Cheap,
    /// idempotent (see ReservedBlankAssetService) — a no-op once it already exists.
    /// </summary>
    private void EnsureBlankForCurrentSelection()
    {
        var alreadyExists = _project.Metatiles.Any(m => m.Kind == SelectedKind && m.GridSize == DraftGridSize && m.IsReservedBlank);
        if (alreadyExists) return; // no-op — don't spuriously mark the project dirty just for opening/browsing the editor

        ReservedBlankAssetService.EnsureBlankMetatile(_project, SelectedKind, DraftGridSize);
        HasChanges = true; // genuinely just created a metatile (and, the very first time, its category's reserved blank tile)
    }

    partial void OnDraftNameChanged(string value) => UpdateDraftValidity();

    /// <summary>Loads an existing metatile into the draft for editing — Create/Save then writes back into this SAME metatile (see <see cref="IsEditingExisting"/>). Only fires for a genuine selection (the list itself is already filtered to SelectedKind, so there's never a Kind mismatch to reconcile); deselecting (value null, e.g. via NewMetatile) does NOT touch the draft — the caller is responsible for resetting it if that's what deselecting should mean.</summary>
    partial void OnSelectedMetatileChanged(MetatileListItemViewModel? value)
    {
        ListSelection = value;
        if (value is null) return;

        var metatile = value.Metatile;
        var settings = AppSettingsStore.Load();
        settings.LastSelectedMetatileId = metatile.Id;
        AppSettingsStore.Save(settings);

        DraftName = metatile.Name;
        // metatile.GridSize is always exactly DraftGridSize (the project-wide lock — see MetatileService.Create's
        // own enforcement), so DraftCells is already the right size from the constructor's ResetDraft() call;
        // nothing here needs to (or can, DraftGridSize is get-only) trigger another one.

        for (var i = 0; i < metatile.Cells.Count && i < DraftCells.Count; i++)
        {
            var sourceCell = metatile.Cells[i];
            var targetCell = DraftCells[i];
            targetCell.TileAsset = _project.Assets.FirstOrDefault(a => a.Id == sourceCell.TileAssetId);
            targetCell.MirrorX = sourceCell.MirrorX;
            targetCell.MirrorY = sourceCell.MirrorY;
            targetCell.Rotate = sourceCell.Rotate;
            targetCell.PaletteSlotOverride = sourceCell.PaletteSlotOverride;
        }
    }

    /// <summary>
    /// Tile8Bpp sub-folders are "banks" of the same logical content (see
    /// <see cref="AssetCategoryExtensions.SharesPaletteAcrossFolders"/> — e.g. whichever Layer2 tile set
    /// is currently active), addressed by the game directly. By default, sub-folder tiles are excluded
    /// because their exported <c>t8_subfolder_name: equ N</c> label is a per-file LOCAL index, not the
    /// project-wide rank a metatile cell's tileIndex uses. When <see cref="AppSettings.SubfolderAssetsInEditor"/>
    /// is on, Tile8Bpp sub-folder tiles are included and their tileIndex at export IS the local sub-folder
    /// index, which matches the label. Tile4Bpp sub-folders DO exist (tilemap tile animation frame banks),
    /// but a frame tile is never placeable in a metatile by design, so Tile4Bpp stays root-only here whatever
    /// that setting says: a frame's whole purpose is to be copied over a placed tile's pattern at runtime.
    /// </summary>
    private void RefreshTilePalette()
    {
        var category = SelectedKind == MetatileKind.FourBpp ? AssetCategory.Tile4Bpp : AssetCategory.Tile8Bpp;
        _paletteHasSubfolders = category == AssetCategory.Tile8Bpp
                                && (AppSettingsStore.Load().SubfolderAssetsInEditor ?? false);
        TilePalette = new ObservableCollection<TilePaletteItemViewModel>(
            _project.Assets.Where(a => a.Category == category && IsInPalette(a))
                .OrderBy(a => a.SortIndex).Select(a => new TilePaletteItemViewModel(a, _project, _renderCache)));
        RefreshCounts();
    }

    private bool _paletteHasSubfolders;

    /// <summary>In: a tile of the current Kind. Out: whether the palette lists it.</summary>
    private bool IsInPalette(GraphicsAsset tile) => _paletteHasSubfolders || tile.FolderPath == tile.Category.ToFolderPath();

    /// <summary>In: every metatile selected in the list. Unpicks the palette tile if there are any, updates the marks and totals.</summary>
    public void MarkTilesOf(IEnumerable<Metatile> selected)
    {
        _selectedMetatileIds = selected.Select(m => m.Id).ToHashSet();
        if (_selectedMetatileIds.Count > 0) SelectedPaletteTile = null;
        RefreshMarks();
    }

    partial void OnSelectedPaletteTileChanged(TilePaletteItemViewModel? value)
    {
        if (value is not null)
        {
            // Only one list has a selection at a time.
            _clearingListForTile = true;
            ListSelection = null;
            _clearingListForTile = false;
        }
        OutlinePickedTile();
        RefreshMarks();
    }

    private void OutlinePickedTile()
    {
        foreach (var item in Metatiles) item.MarkCellsWith(SelectedPaletteTile?.Asset.Id);
    }

    /// <summary>Recounts everything for the current Kind.</summary>
    private void RefreshCounts()
    {
        var tilesInMetatiles = MetatileUsageService.FindTilesInMetatiles(_project);
        var inMetatiles = TilePalette.Count(t => tilesInMetatiles.Contains(t.Asset.Id));
        TileCountText = $"Tiles: {TilePalette.Count}, in metatiles: {inMetatiles}, not in any: {TilePalette.Count - inMetatiles}";

        _usedMetatileIds = MetatileUsageService.FindUsedMetatiles(_project, SelectedKind);
        _usedTileIds = _project.Metatiles.Where(m => _usedMetatileIds.Contains(m.Id))
            .SelectMany(m => m.Cells).Select(c => c.TileAssetId).ToHashSet();
        var total = _project.Metatiles.Count(m => m.Kind == SelectedKind);
        MetatileCountText = $"Metatiles: {total}, used: {_usedMetatileIds.Count}, unused: {total - _usedMetatileIds.Count}";

        RefreshMarks();
    }

    /// <summary>Frames in both lists and the totals of what is selected or marked. A tile is used when a used metatile contains it.</summary>
    private void RefreshMarks()
    {
        var selected = Metatiles.Where(m => _selectedMetatileIds.Contains(m.Metatile.Id)).ToList();
        var selectedTileIds = selected.SelectMany(m => m.Metatile.Cells).Select(c => c.TileAssetId).ToHashSet();

        foreach (var tile in TilePalette)
        {
            var inSelected = selectedTileIds.Contains(tile.Asset.Id);
            var used = _usedTileIds.Contains(tile.Asset.Id);
            tile.ShowUsedFrame = inSelected && used;
            tile.ShowUnusedFrame = (inSelected || tile == SelectedPaletteTile) && !used;
        }
        foreach (var item in Metatiles)
        {
            var used = _usedMetatileIds.Contains(item.Metatile.Id);
            item.ShowUsedFrame = item.ContainsPickedTile && used;
            item.ShowUnusedFrame = (item.ContainsPickedTile || _selectedMetatileIds.Contains(item.Metatile.Id)) && !used;
        }

        (SelectedTilesText, SelectedTilesUnused) = Describe("In selected metatiles",
            TilePalette.Where(t => selectedTileIds.Contains(t.Asset.Id)).Select(t => (t.Name, _usedTileIds.Contains(t.Asset.Id))));
        (SelectedMetatilesText, SelectedMetatilesUnused) = Describe("Selected",
            selected.Select(m => (m.Name, _usedMetatileIds.Contains(m.Metatile.Id))));
        (PickedTileMetatilesText, PickedTileMetatilesUnused) = Describe("With picked tile",
            Metatiles.Where(m => m.ContainsPickedTile).Select(m => (m.Name, _usedMetatileIds.Contains(m.Metatile.Id))));
    }

    /// <summary>Out: the totals line and, for its tooltip, the names of the unused items.</summary>
    private static (string Text, string Unused) Describe(string label, IEnumerable<(string Name, bool Used)> items)
    {
        const int maxNames = 40;
        var all = items.ToList();
        var unused = all.Where(i => !i.Used).Select(i => i.Name).ToList();
        var names = unused.Count == 0 ? "none" : string.Join(", ", unused.Take(maxNames));
        if (unused.Count > maxNames) names += $" and {unused.Count - maxNames} more";
        return ($"{label}: {all.Count}, used: {all.Count - unused.Count}, unused: {unused.Count}", $"Unused: {names}");
    }

    private void RefreshMetatileList()
    {
        Metatiles = new ObservableCollection<MetatileListItemViewModel>(
            _project.Metatiles.Where(m => m.Kind == SelectedKind).OrderBy(m => m.SortIndex).Select(m => new MetatileListItemViewModel(m, _project, _renderCache)));
        OutlinePickedTile();
        RefreshCounts();
    }

    /// <summary>
    /// Drag-and-drop reorder: moves <paramref name="dragged"/> to sit immediately before/after
    /// <paramref name="target"/> in this Kind's gallery, then reassigns real export indices to match —
    /// rewriting every map cell that referenced one of the affected metatiles (see
    /// <see cref="MetatileReorderService"/>, since unlike a tile/sprite's SortIndex a metatile's IS the
    /// literal exported map-cell byte). Restricted to the SAME GridSize — the project is normally locked
    /// to one shared GridSize anyway (see ProjectState.MetatileGridSize), so this only ever matters for a
    /// legacy project migrated in with a genuine pre-existing mix; reordering across GridSizes would be
    /// numerically harmless but pointless (no map ever compares ranks across GridSizes) and needlessly
    /// widens what gets touched. Uses ObservableCollection.Move (not Remove+Insert) so WPF repositions the
    /// existing container instead of tearing it down — same fix as the main tree's own drag-reorder had
    /// to apply, to avoid the exact same "scroll jumps to the top on every drop" bug.
    /// </summary>
    public void ReorderMetatile(Guid draggedMetatileId, Guid targetMetatileId, bool insertAfter)
    {
        if (draggedMetatileId == targetMetatileId) return;
        var draggedItem = Metatiles.FirstOrDefault(m => m.Metatile.Id == draggedMetatileId);
        var targetItem = Metatiles.FirstOrDefault(m => m.Metatile.Id == targetMetatileId);
        if (draggedItem is null || targetItem is null) return;

        var dragged = draggedItem.Metatile;
        var target = targetItem.Metatile;
        if (dragged.IsReservedBlank) return; // must always stay first
        if (dragged.GridSize != target.GridSize) return;
        if (target.IsReservedBlank && !insertAfter) return; // would bump it out of the first slot

        var oldIndex = Metatiles.IndexOf(draggedItem);
        var targetIndex = Metatiles.IndexOf(targetItem);
        var targetIndexAfterRemoval = oldIndex < targetIndex ? targetIndex - 1 : targetIndex;
        var newIndex = insertAfter ? targetIndexAfterRemoval + 1 : targetIndexAfterRemoval;
        Metatiles.Move(oldIndex, newIndex);

        var sameGroup = Metatiles
            .Where(m => m.Metatile.GridSize == dragged.GridSize)
            .Select(m => m.Metatile)
            .ToList();
        MetatileReorderService.Reorder(_project, sameGroup);

        HasChanges = true;
        StatusText = $"Reordered '{dragged.Name}'.";
        IsStatusError = false;
    }

    private void ResetDraft()
    {
        var isFourBpp = SelectedKind == MetatileKind.FourBpp;
        var cells = new ObservableCollection<MetatileCellViewModel>();
        for (var i = 0; i < DraftGridSize * DraftGridSize; i++)
        {
            var cell = new MetatileCellViewModel(_project, isFourBpp);
            cell.PropertyChanged += (_, _) => OnDraftCellChanged();
            cells.Add(cell);
        }
        DraftCells = cells;
        OnDraftCellChanged();
    }

    private void OnDraftCellChanged()
    {
        RenderDraftPreview();
        UpdateDraftValidity();
    }

    private void UpdateDraftValidity() =>
        IsDraftValid = !string.IsNullOrWhiteSpace(DraftName) && DraftCells.Count > 0 && DraftCells.All(c => c.TileAsset is not null);

    private void RenderDraftPreview()
    {
        if (DraftCells.Count == 0 || DraftCells.Any(c => c.TileAsset is null))
        {
            DraftPreview = null;
            return;
        }

        var draft = new Metatile
        {
            Name = "(preview)",
            Kind = SelectedKind,
            GridSize = DraftGridSize,
            Cells = BuildCellsFromDraft()
        };
        DraftPreview = TileGridBitmapRenderer.RenderMetatile(draft, _project);
    }

    /// <summary>Only ever called once <see cref="IsDraftValid"/> is confirmed true, so every cell is guaranteed to have a TileAsset.</summary>
    private List<MetatileCell> BuildCellsFromDraft() =>
        DraftCells.Select(c => new MetatileCell
        {
            TileAssetId = c.TileAsset!.Id,
            MirrorX = c.MirrorX,
            MirrorY = c.MirrorY,
            Rotate = c.Rotate,
            PaletteSlotOverride = c.PaletteSlotOverride
        }).ToList();

    /// <summary>Ctrl+click clears a cell back to empty so a mis-painted cell can be corrected before Create/Save (matches the Map Editor's Ctrl=erase convention) — every cell still needs a real tile before the draft is valid to save, this is a drafting convenience, not a way to leave a permanent gap. Otherwise a plain click paints it with the selected palette tile.</summary>
    [RelayCommand]
    private void AssignSelectedTileToCell(MetatileCellViewModel? cell)
    {
        if (cell is null) return;

        if (System.Windows.Input.Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Control))
        {
            cell.TileAsset = null;
            cell.PaletteSlotOverride = null;
            return;
        }

        if (SelectedPaletteTile is null) return;
        AssignTileToCell(cell, SelectedPaletteTile.Asset);
    }

    /// <summary>Shared by the click-to-paint command above and drag-and-drop from the tile palette (MetatileEditorWindow.xaml.cs's drop handler) — the one real assignment, so the two entry points can never diverge.</summary>
    public void AssignTileToCell(MetatileCellViewModel cell, GraphicsAsset asset)
    {
        cell.TileAsset = asset;
        cell.PaletteSlotOverride = null; // a newly-assigned tile always starts at its own native slot — an override left over from whatever tile occupied this cell before would very likely point at the wrong colours for the new one
    }

    /// <summary>Creates a new metatile, or — if <see cref="SelectedMetatile"/> is currently loaded into the draft for editing — saves the changes back into that SAME metatile in place instead (see <see cref="MetatileService.Update"/>: Id/Kind/GridSize/SortIndex never change, so every map already placing it just picks up the new cells).</summary>
    [RelayCommand]
    private void CreateMetatile()
    {
        if (!IsDraftValid)
        {
            StatusText = "Assign a tile to every cell first.";
            IsStatusError = true;
            return;
        }

        var cells = BuildCellsFromDraft();

        if (SelectedMetatile is { } editing)
        {
            var updateResult = MetatileService.Update(_project, editing.Metatile, DraftName, cells);
            if (!updateResult.Success)
            {
                StatusText = updateResult.Error;
                IsStatusError = true;
                return;
            }

            var savedName = updateResult.Metatile!.Name;
            HasChanges = true;
            RefreshMetatileList();
            // RefreshMetatileList() rebuilds every MetatileListItemViewModel from scratch, so the OLD
            // SelectedMetatile instance is no longer present in the new Metatiles collection — if left
            // as-is, the SelectedItem binding drops it to null on its own, which silently flips
            // IsEditingExisting to false and leaves the draft's already-edited cells sitting there, so
            // the very next Create click would create a DUPLICATE of what was just saved instead of
            // being a no-op. Explicitly finishing the edit (same shape as NewMetatile) makes the
            // post-save state unambiguous instead of relying on whatever the binding happens to do.
            SelectedMetatile = null;
            DraftName = "metatile";
            ResetDraft();
            StatusText = $"Saved '{savedName}'.";
            IsStatusError = false;
            return;
        }

        var result = MetatileService.Create(_project, DraftName, SelectedKind, DraftGridSize, cells);
        if (!result.Success)
        {
            StatusText = result.Error;
            IsStatusError = true;
            return;
        }

        HasChanges = true;
        RefreshMetatileList();
        ResetDraft();
        StatusText = $"Created '{result.Metatile!.Name}'.";
        IsStatusError = false;
    }

    /// <summary>
    /// The gallery's right-click "Rename..." (and F2) path — renaming is already possible by selecting a
    /// metatile, editing the Name box and saving, but that is far from obvious and needs every draft cell
    /// filled first; this is the direct route, and it never disturbs whatever is in the draft.
    ///
    /// On a GridSize=1 project a metatile is a 1:1 wrapper around a single tile (same reasoning as
    /// <see cref="DeleteOneMetatile"/>'s "delete the underlying tile instead" routing) and
    /// <see cref="AssetImporter"/> creates it carrying that tile's own name, so a rename here renames the
    /// tile too — otherwise the Project Tree would keep showing the old name for what the user sees as the
    /// same thing. <see cref="RenamedTileAssetIds"/> carries that back to MainWindow, which owns the tree.
    /// The reserved blank metatile/tile is never renamed (see <see cref="MetatileService.Rename"/>), and a
    /// name already taken on EITHER side is refused before anything is written, so the two can't half-apply.
    /// </summary>
    public void RenameMetatile(Metatile metatile, string newName)
    {
        newName = newName.Trim();
        var tileAsset = UnderlyingTileForRename(metatile);
        if (tileAsset is not null && IsAssetNameTaken(tileAsset.Id, newName))
        {
            StatusText = $"Another tile/sprite already uses the name '{newName}' — names become ASM export labels, so they must be unique.";
            IsStatusError = true;
            return;
        }

        var result = MetatileService.Rename(_project, metatile, newName);
        if (!result.Success)
        {
            StatusText = result.Error;
            IsStatusError = true;
            return;
        }

        if (tileAsset is not null)
        {
            tileAsset.Name = metatile.Name;
            RenamedTileAssetIds.Add(tileAsset.Id);
        }

        // Deliberately NOT a RefreshMetatileList() — that rebuilds every item, which drops the ListBox
        // selection and would silently abandon an in-progress draft edit of this very metatile. Nudging
        // the one affected item's Name notification keeps everything else exactly as it was.
        if (Metatiles.FirstOrDefault(m => m.Metatile.Id == metatile.Id) is { } item) item.NotifyNameChanged();
        // If this metatile is the one currently loaded for editing, the draft's Name box still holds the
        // OLD name — leaving it would rename it straight back on the next "Save Changes".
        if (SelectedMetatile?.Metatile.Id == metatile.Id) DraftName = metatile.Name;

        HasChanges = true;
        StatusText = tileAsset is null
            ? $"Renamed to '{metatile.Name}'."
            : $"Renamed metatile and its tile to '{metatile.Name}'.";
        IsStatusError = false;
    }

    /// <summary>Live validation for the rename dialog (<see cref="ZxNext.App.Views.RenameAssetWindow"/>) — a candidate is taken if any OTHER metatile uses it, or, when the underlying tile would be renamed alongside it (see <see cref="RenameMetatile"/>), if any other tile/sprite does.</summary>
    public bool IsRenameNameTaken(Metatile metatile, string candidate)
    {
        if (MetatileService.IsNameTaken(_project, candidate, metatile.Id)) return true;
        return UnderlyingTileForRename(metatile) is { } tileAsset && IsAssetNameTaken(tileAsset.Id, candidate);
    }

    private bool IsAssetNameTaken(Guid assetId, string candidate) =>
        _project.Assets.Any(a => a.Id != assetId && string.Equals(a.Name, candidate.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The single tile a GridSize=1 metatile wraps, when renaming the metatile should rename that tile too — null for every multi-cell metatile (whose cells are shared tiles with names of their own), for the reserved blank, and for the obscure case of a 1x1 metatile pointing at the reserved blank tile (whose name is generated and must stay as it is).</summary>
    private GraphicsAsset? UnderlyingTileForRename(Metatile metatile)
    {
        if (metatile.GridSize != 1 || metatile.IsReservedBlank) return null;
        if (metatile.Cells.FirstOrDefault() is not { } cell) return null;
        return _project.Assets.FirstOrDefault(a => a.Id == cell.TileAssetId) is { IsReservedBlank: false } tileAsset ? tileAsset : null;
    }

    /// <summary>Tiles added to and removed from the project by rotating or mirroring; the owner updates its tree.</summary>
    public event Action<IReadOnlyList<GraphicsAsset>, IReadOnlyList<Guid>>? TilesChanged;

    /// <summary>8bpp tiles made here by rotating or mirroring. One that no metatile shows any more is removed again.</summary>
    private readonly HashSet<Guid> _turnedTileIds = [];

    /// <summary>In: metatiles. Puts a copy right after each. Out: the copies, for the window to select.</summary>
    public List<MetatileListItemViewModel> CopyMetatiles(IReadOnlyList<Metatile> metatiles)
    {
        var copies = new List<MetatileListItemViewModel>();
        if (HasUnsavedDraftOf(metatiles)) return copies;

        string? error = null;
        foreach (var metatile in metatiles)
        {
            var result = MetatileTurnService.CopyNextTo(_project, metatile);
            if (result.Metatile is not { } copy)
            {
                error = result.Error;
                break;
            }
            // Inserted, not rebuilt: the list keeps its scroll position.
            var item = new MetatileListItemViewModel(copy, _project, _renderCache);
            Metatiles.Insert(Metatiles.IndexOf(Metatiles.First(m => m.Metatile == metatile)) + 1, item);
            copies.Add(item);
        }

        if (copies.Count > 0) HasChanges = true;
        RefreshCounts();
        StatusText = copies.Count == 1 ? $"Copied to '{copies[0].Name}'." : $"Copied {copies.Count} metatile(s).";
        if (error is not null) StatusText += " " + error;
        IsStatusError = error is not null;
        return copies;
    }

    /// <summary>In: metatiles, how to turn them. Turns each in place, on the maps too. Out: their new list items, for the window to select.</summary>
    public List<MetatileListItemViewModel> TurnMetatiles(IReadOnlyList<Metatile> metatiles, PictureTurn turn)
    {
        var items = new List<MetatileListItemViewModel>();
        if (metatiles.Count == 0 || HasUnsavedDraftOf(metatiles)) return items;

        var created = metatiles.SelectMany(m => MetatileTurnService.Turn(_project, m, turn)).ToList();
        _turnedTileIds.UnionWith(created.Select(t => t.Id));
        var shown = MetatileUsageService.FindTilesInMetatiles(_project);
        var removed = _turnedTileIds.Where(id => !shown.Contains(id)).ToList();
        foreach (var id in removed)
        {
            _project.RemoveAsset(id);
            _turnedTileIds.Remove(id);
            if (TilePalette.FirstOrDefault(t => t.Asset.Id == id) is { } old) TilePalette.Remove(old);
        }
        created.RemoveAll(t => removed.Contains(t.Id));
        foreach (var tile in created.Where(IsInPalette)) TilePalette.Add(new TilePaletteItemViewModel(tile, _project, _renderCache));

        // Replaced one by one, not rebuilt: the list keeps its scroll position.
        foreach (var metatile in metatiles)
        {
            var item = new MetatileListItemViewModel(metatile, _project, _renderCache);
            Metatiles[Metatiles.IndexOf(Metatiles.First(m => m.Metatile == metatile))] = item;
            items.Add(item);
        }

        HasChanges = true;
        RefreshCounts();
        if (created.Count > 0 || removed.Count > 0) TilesChanged?.Invoke(created, removed);

        var done = turn == PictureTurn.RotateClockwise ? "Rotated" : "Mirrored";
        var maps = metatiles.SelectMany(m => ReferenceIntegrityService.FindMapsReferencingMetatile(_project, m)).Select(x => x.Map).Distinct().Count();
        StatusText = (metatiles.Count == 1 ? $"{done} '{metatiles[0].Name}'." : $"{done} {metatiles.Count} metatile(s).")
            + (maps > 0 ? $" It changed on {maps} map(s) too." : "")
            + (created.Count > 0 ? $" Added {created.Count} tile(s)." : "");
        IsStatusError = false;
        return items;
    }

    /// <summary>True, with a message, when one of these is open on the right with changes that are not saved: they would be lost.</summary>
    private bool HasUnsavedDraftOf(IReadOnlyList<Metatile> metatiles)
    {
        if (SelectedMetatile?.Metatile is not { } open || !metatiles.Contains(open)) return false;
        var same = DraftName == open.Name && DraftCells.Count == open.Cells.Count && DraftCells.Zip(open.Cells).All(p =>
            p.First.TileAsset?.Id == p.Second.TileAssetId && p.First.MirrorX == p.Second.MirrorX && p.First.MirrorY == p.Second.MirrorY
            && p.First.Rotate == p.Second.Rotate && p.First.PaletteSlotOverride == p.Second.PaletteSlotOverride);
        if (same) return false;
        StatusText = $"'{open.Name}' has unsaved changes on the right. Press 'Save Changes' or 'New' first.";
        IsStatusError = true;
        return true;
    }

    /// <summary>Deselects whatever's loaded for editing and clears the draft, so the next Create starts a brand-new metatile instead of saving over the one that was selected.</summary>
    [RelayCommand]
    private void NewMetatile()
    {
        SelectedMetatile = null;
        DraftName = "metatile";
        ResetDraft();
    }

    /// <summary>
    /// Called by the View with whatever's currently selected in the "Existing metatiles" ListBox (native
    /// WPF multi-select — Ctrl/Shift+click; not a bound Command since SelectedItems isn't a bindable
    /// property). Exactly one selected uses <see cref="DeleteOneMetatile"/>'s detailed per-map confirmation;
    /// two or more use <see cref="DeleteMetatilesBatch"/>'s single "delete N?" confirmation instead.
    /// </summary>
    public void DeleteMetatiles(IReadOnlyList<Metatile> metatiles)
    {
        if (metatiles.Count == 0) return;
        if (metatiles.Count == 1)
        {
            DeleteOneMetatile(metatiles[0]);
            return;
        }
        DeleteMetatilesBatch(metatiles.ToList(), $"Delete {metatiles.Count} metatile(s)?", "Delete metatiles");
    }

    private void DeleteOneMetatile(Metatile metatile)
    {
        // The reserved blank metatile stays unconditionally undeletable — unrelated to the cascade below.
        if (metatile.IsReservedBlank)
        {
            StatusText = $"Cannot delete '{metatile.Name}': it's the reserved blank metatile every map's grid cells default to.";
            IsStatusError = true;
            return;
        }

        // GridSize=1 metatiles are thin 1:1 wrappers around a single tile (see ProjectState.MetatileGridSize's
        // own doc comment: "painting a GridSize=1 map is really painting tiles directly"). Deleting just the
        // wrapper here would leave the tile itself behind with no metatile to reference it — permanently
        // unpaintable on any map (the Map Editor's palette is driven by the metatile list, not the raw tile
        // list) while still occupying palette/bank space. So for GridSize=1, "delete this metatile" really
        // means "delete the underlying tile", routed through the SAME cascade the Project Tree's own tile
        // delete already uses (CascadeDeletionService), which already correctly removes this wrapper
        // metatile as part of that cascade. Falls through to the plain metatile-only delete below only for
        // the (never created by this app's own UI) case of a non-reserved 1x1 metatile whose cell happens
        // to reference the reserved blank tile — that tile itself must never become deletable.
        if (metatile.GridSize == 1)
        {
            var tileAsset = _project.Assets.FirstOrDefault(a => a.Id == metatile.Cells[0].TileAssetId);
            if (tileAsset is not null && !tileAsset.IsReservedBlank)
            {
                // For 1x1 the metatile and its tile are one unit — a locked tile blocks the whole
                // delete, including the wrapper (deleting just the wrapper would orphan the tile).
                if (tileAsset.IsLocked)
                {
                    StatusText = $"Cannot delete '{tileAsset.Name}': it is locked. Unlock it in the project tree first.";
                    IsStatusError = true;
                    return;
                }
                DeleteUnderlyingTile(tileAsset);
                return;
            }
        }

        // Being placed on a map is no longer a hard block — confirm the cascade instead (affected cells
        // become Blank, see MetatileService.DeleteCascading).
        var maps = ReferenceIntegrityService.FindMapsReferencingMetatile(_project, metatile);
        var warnings = AutoTiler.DescribeLosses(_project, [metatile]);
        if (maps.Count > 0)
        {
            var detail = string.Join(", ", maps.Select(x => $"{x.Map.Name} ({x.CellCount} cell(s))"));
            warnings.Insert(0, $"'{metatile.Name}' is placed on map(s) {detail}. Those cells will become Blank (the Map Editor still shows them faintly).");
        }
        if (warnings.Count > 0)
        {
            var confirm = ScrollableMessageWindow.Show(
                $"Delete '{metatile.Name}'?\n\n{string.Join("\n", warnings)}\nThis cannot be undone.",
                "Delete metatile", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;
        }

        var deletedName = metatile.Name;
        MetatileService.DeleteCascading(_project, metatile);
        HasChanges = true;
        // Selecting a metatile in the library always loads it into the draft (see
        // OnSelectedMetatileChanged), so whatever's in the draft right now IS the thing just deleted —
        // leaving it there would let the next Create click recreate a copy of what was just removed.
        SelectedMetatile = null;
        DraftName = "metatile";
        ResetDraft();
        RefreshMetatileList();
        StatusText = $"Deleted '{deletedName}'.";
        IsStatusError = false;
    }

    /// <summary>
    /// GridSize=1's real delete target — see the comment where this is called from. Mirrors MainViewModel's
    /// own tile-delete flow (CascadeDeletionService plan/execute, RemoveAsset, palette compaction) but
    /// scoped to exactly one tile and without any Project Tree of its own to update — <see cref="DeletedTileAssetIds"/>
    /// carries the id back to MainWindow for that, once this dialog closes.
    /// </summary>
    private void DeleteUnderlyingTile(GraphicsAsset tileAsset)
    {
        var impact = CascadeDeletionService.PlanAssetDeletion(_project, [tileAsset]);

        var confirmLines = new List<string> { $"Delete '{tileAsset.Name}'?" };
        if (!impact.IsEmpty)
        {
            if (impact.AffectedMetatiles.Count > 0)
            {
                confirmLines.Add($"Also deletes {impact.AffectedMetatiles.Count} metatile(s) that use it: {string.Join(", ", impact.AffectedMetatiles.Select(m => m.Name))}.");
                confirmLines.AddRange(AutoTiler.DescribeLosses(_project, impact.AffectedMetatiles));
            }
            if (impact.AffectedMapCells.Count > 0)
            {
                var cellDetail = string.Join(", ", impact.AffectedMapCells.Select(x => $"{x.Map.Name} ({x.CellCount} cell(s))"));
                confirmLines.Add($"{impact.AffectedMapCells.Sum(x => x.CellCount)} map cell(s) will become Blank (the Map Editor still shows them faintly): {cellDetail}.");
            }
        }
        confirmLines.Add("This cannot be undone.");

        var confirm = ScrollableMessageWindow.Show(string.Join("\n", confirmLines), "Delete tile", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        ExecuteTileDeletion(tileAsset, impact);
        SelectedMetatile = null;
        DraftName = "metatile";
        ResetDraft();
        RefreshMetatileList();
        RefreshTilePalette();
        StatusText = $"Deleted '{tileAsset.Name}'.";
        IsStatusError = false;
    }

    /// <summary>The actual mutation shared by <see cref="DeleteUnderlyingTile"/> (single item, its own confirmation) and <see cref="DeleteUnused"/> (a whole batch, confirmed once for the group) — cascade execute, RemoveAsset, palette compaction, and recording the id for MainWindow's Project Tree sync. No confirmation and no StatusText/list-refresh here — each caller owns those on its own terms.</summary>
    private void ExecuteTileDeletion(GraphicsAsset tileAsset, CascadeDeletionImpact impact)
    {
        if (!impact.IsEmpty) CascadeDeletionService.ExecuteAssetDeletion(_project, [tileAsset], impact);

        _project.RemoveAsset(tileAsset.Id);
        if (tileAsset.Category.UsesPaletteBank()) _project.CompactPaletteBank(tileAsset.Category);
        else _project.CompactFlatPalette(tileAsset.Category, tileAsset.FolderPath);

        DeletedTileAssetIds.Add(tileAsset.Id);
        HasChanges = true;
    }

    /// <summary>
    /// Deletes every metatile of the current <see cref="SelectedKind"/> that no map places — the reserved
    /// blank is never a candidate (it's never "used" by a map cell reference in the first place, but is
    /// excluded explicitly rather than relying on that), and on GridSize=1 a metatile whose underlying tile
    /// is <see cref="ZxNext.Core.Model.GraphicsAsset.IsLocked"/> is skipped too. On a GridSize=1 project this
    /// deletes the underlying tile instead, same as a single "Delete selected" now does (see <see cref="DeleteMetatile"/>) —
    /// but the "unused" check there is stricter than a plain <see cref="ReferenceIntegrityService.FindMapsReferencingMetatile"/>
    /// call: it asks <see cref="CascadeDeletionService.PlanAssetDeletion"/> whether deleting the TILE would
    /// blank any real map cell, which also catches the (obscure, never producible via this app's own UI)
    /// case of a second 1x1 metatile manually created to wrap the same tile — if THAT sibling is placed on
    /// a map, the tile itself is not actually safe to delete even though the one metatile being considered
    /// here is. Deliberately checks <see cref="CascadeDeletionImpact.AffectedMapCells"/>, NOT
    /// <see cref="CascadeDeletionImpact.IsEmpty"/> — IsEmpty only looks at AffectedMetatiles/AffectedSpritePlacements,
    /// and AffectedMetatiles always includes the tile's own wrapper (itself), so IsEmpty is never true for
    /// any tile that has a metatile at all and would wrongly skip every single candidate. One confirmation
    /// for the whole batch, not one per metatile.
    /// </summary>
    [RelayCommand]
    private void DeleteUnused()
    {
        var toDelete = new List<Metatile>();
        var inSets = 0;
        foreach (var item in Metatiles)
        {
            var metatile = item.Metatile;
            if (metatile.IsReservedBlank) continue;

            if (metatile.GridSize == 1)
            {
                var tileAsset = _project.Assets.FirstOrDefault(a => a.Id == metatile.Cells[0].TileAssetId);
                if (tileAsset is null || tileAsset.IsReservedBlank || tileAsset.IsLocked) continue;
                if (CascadeDeletionService.PlanAssetDeletion(_project, [tileAsset]).AffectedMapCells.Count > 0) continue;
                if (CascadeDeletionService.PlanAssetDeletion(_project, [tileAsset]).AffectedMetatiles.Any(m => AutoTiler.IsInSet(_project, m.Id))) inSets++;
                else toDelete.Add(metatile);
            }
            else if (ReferenceIntegrityService.FindMapsReferencingMetatile(_project, metatile).Count == 0)
            {
                if (AutoTiler.IsInSet(_project, metatile.Id)) inSets++;
                else toDelete.Add(metatile);
            }
        }
        var keptText = inSets > 0 ? $" {inSets} not on any map stay: a set uses them." : "";

        if (toDelete.Count == 0)
        {
            StatusText = "No unused metatiles to delete." + keptText;
            IsStatusError = false;
            return;
        }

        DeleteMetatilesBatch(toDelete, $"Delete {toDelete.Count} unused metatile(s)?{keptText}", "Delete unused metatiles");
    }

    /// <summary>
    /// Shared batch-delete core for <see cref="DeleteUnused"/> and <see cref="DeleteMetatile"/> (when one
    /// or more metatiles are Ctrl+click multi-selected) — one confirmation for the whole group, then the
    /// same GridSize=1-aware tile-vs-metatile routing <see cref="DeleteMetatile"/>'s single-item path uses.
    /// The confirmation aggregates map-cell impact across EVERY metatile in the batch into one combined
    /// per-map breakdown (same shape as <see cref="DeleteOneMetatile"/>'s own single-item detail, and as
    /// MainViewModel's own multi-asset delete confirmation) — for <see cref="DeleteUnused"/> specifically
    /// this is always empty by construction (nothing "unused" can have map impact), but a hand-picked
    /// multi-selection can very much include metatiles still placed on maps, and the caller has no way to
    /// know that without this. The confirmation also names every metatile in the batch, the same way the
    /// tile/sprite "Delete unused..." sweep does. Re-checks each metatile is still actually present before deleting it, since
    /// deleting one GridSize=1 entry can cascade-remove a sibling metatile too (an obscure duplicate-wrapper
    /// edge case — see <see cref="DeleteUnused"/>'s own doc comment). Multi-selection flags need no explicit
    /// clearing — <see cref="RefreshMetatileList"/> rebuilds every item fresh (defaulting to unselected).
    /// </summary>
    private void DeleteMetatilesBatch(List<Metatile> metatiles, string headline, string confirmTitle)
    {
        var perMapCells = new Dictionary<MapAsset, int>();
        var lockedSkipped = 0;
        foreach (var metatile in metatiles)
        {
            if (metatile.IsReservedBlank) continue;

            if (metatile.GridSize == 1)
            {
                var tileAsset = _project.Assets.FirstOrDefault(a => a.Id == metatile.Cells[0].TileAssetId);
                if (tileAsset is null || tileAsset.IsReservedBlank) continue;
                if (tileAsset.IsLocked) { lockedSkipped++; continue; }
                foreach (var (map, count) in CascadeDeletionService.PlanAssetDeletion(_project, [tileAsset]).AffectedMapCells)
                {
                    perMapCells[map] = perMapCells.GetValueOrDefault(map) + count;
                }
            }
            else
            {
                foreach (var (map, count) in ReferenceIntegrityService.FindMapsReferencingMetatile(_project, metatile))
                {
                    perMapCells[map] = perMapCells.GetValueOrDefault(map) + count;
                }
            }
        }

        // Name every metatile in the batch, not just a count: the tile/sprite sweep
        // (MainViewModel.DeleteUnusedAssets) has always listed names, and a count alone gives no real
        // chance to say no to an irreversible delete. ScrollableMessageWindow scrolls, so a long list is
        // fine. For a GridSize=1 entry the name shown is the wrapper's, which is its tile's own name.
        var confirmLines = new List<string>
        {
            headline,
            "",
            string.Join(", ", metatiles.Where(m => !m.IsReservedBlank).Select(m => m.Name)),
            "",
        };
        confirmLines.AddRange(AutoTiler.DescribeLosses(_project, metatiles));
        if (lockedSkipped > 0)
        {
            confirmLines.Add($"{lockedSkipped} locked tile(s) will be skipped.");
        }
        if (perMapCells.Count > 0)
        {
            var detail = string.Join(", ", perMapCells.Select(kv => $"{kv.Key.Name} ({kv.Value} cell(s))"));
            confirmLines.Add($"{perMapCells.Values.Sum()} map cell(s) will become Blank (the Map Editor still shows them faintly): {detail}.");
        }
        confirmLines.Add("This cannot be undone.");

        var confirm = ScrollableMessageWindow.Show(string.Join("\n", confirmLines), confirmTitle, MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        var deletedCount = 0;
        foreach (var metatile in metatiles)
        {
            if (!_project.Metatiles.Contains(metatile) || metatile.IsReservedBlank) continue;

            if (metatile.GridSize == 1)
            {
                var tileAsset = _project.Assets.FirstOrDefault(a => a.Id == metatile.Cells[0].TileAssetId);
                if (tileAsset is null || tileAsset.IsReservedBlank || tileAsset.IsLocked) continue;
                ExecuteTileDeletion(tileAsset, CascadeDeletionService.PlanAssetDeletion(_project, [tileAsset]));
            }
            else
            {
                MetatileService.DeleteCascading(_project, metatile);
                HasChanges = true;
            }
            deletedCount++;
        }

        SelectedMetatile = null;
        DraftName = "metatile";
        ResetDraft();
        RefreshMetatileList();
        RefreshTilePalette();
        StatusText = $"Deleted {deletedCount} metatile(s).";
        IsStatusError = false;
    }
}
