using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using ZxNext.App;
using ZxNext.App.ViewModels;
using ZxNext.Core.Model;
using ZxNext.Core.Settings;

namespace ZxNext.App.Views;

public partial class MapEditorWindow : Window
{
    private const double MinZoom = 0.25;
    private const double MaxZoom = 8.0;
    private const double ZoomStep = 1.2;

    /// <summary>Mid-drag state for Alt-driven select/move handling — separate from _isDrawing, which is the plain-paint/Ctrl-erase drag.</summary>
    private enum SelectDragMode { None, Marquee, Move }

    private bool _isDrawing;
    private bool _isPanning;
    private Point _panStartMouse;
    private double _panStartHorizontalOffset;
    private double _panStartVerticalOffset;

    private SelectDragMode _selectDragMode;
    private Point _dragStartPixel;

    /// <summary>Brush drag on a grid layer: the cell it started on, the last cell painted, and the axis Shift locked it to.</summary>
    private (int Col, int Row)? _strokeStartCell;
    private (int Col, int Row) _strokeLastCell;
    private StrokeAxis _strokeAxis;
    private enum StrokeAxis { None, Horizontal, Vertical }

    /// <summary>Fill tool: where the left button went down, until it is released (null otherwise).</summary>
    private Point? _fillPressPixel;
    private Point _dragCurrentPixel;

    /// <summary>Which object the Set Type popup is currently open for — set right before opening <see cref="SetTypePopup"/>, read by <see cref="SetTypePopupItem_OnClick"/> once the user picks a type from it.</summary>
    private SpritePlacement? _setTypePopupTarget;

    /// <summary>Which object <see cref="ObjectActionPopup"/> (the right-click Set User Byte/Link/Set Type menu) is currently open for — set right before opening it, read by whichever of its three Click handlers fires. Null in the single-object flow is "not opened yet"; combine with <see cref="_objectActionPopupIsBatch"/> to tell that apart from the batch flow, which also leaves this null (there's no single target, the whole selection is the target).</summary>
    private SpritePlacement? _objectActionPopupTarget;

    /// <summary>True when <see cref="ObjectActionPopup"/> was opened for the current sprite SELECTION (<see cref="MapEditorViewModel.SelectedSprites"/> non-empty) rather than one right-clicked object — its three Click handlers branch on this to call the ...ToSelection batch apply instead of the one-object apply. Set right before <c>ObjectActionPopup.IsOpen = true</c>, alongside hiding the Link button (linking is pairwise, batch-linking a whole selection to itself has no sensible meaning).</summary>
    private bool _objectActionPopupIsBatch;

    /// <summary>Which map <see cref="SaveMapViewState"/>/<see cref="RestoreMapViewState"/> currently track — the map a SelectedMap change is switching AWAY FROM (its viewport is still live in MapScrollViewer/MapZoomTransform at that point, before anything re-renders for the new map), and the map to persist a final snapshot for on window close.</summary>
    private Guid? _viewStateMapId;

    /// <summary>Last-known cursor pixel position over the canvas (updated unconditionally at the top of <see cref="MapCanvasHost_OnMouseMove"/>) — Ctrl+V (see <see cref="MapEditorWindow_OnPreviewKeyDown"/>) has no mouse event of its own to read a position from, so it reads this instead. Stays at its default (0,0) if Ctrl+V is pressed before the mouse has ever moved over the canvas this session — a harmless top-left paste in that edge case, not a crash.</summary>
    private Point _lastCursorPixel;

    public MapEditorWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is MapEditorViewModel vm)
            {
                vm.PropertyChanged += MapEditorVm_OnPropertyChanged;
                vm.SelectedSprites.CollectionChanged += (_, _) => DrawSelectionOverlay();
                vm.MapResized += () => { DrawGrid(); DrawSelectionOverlay(); DrawLinksOverlay(); DrawObjectToolOverlay(); };

                _viewStateMapId = vm.SelectedMap?.Map.Id;
                if (_viewStateMapId is { } initialMapId) RestoreMapViewState(initialMapId, vm);
            }
            DrawGrid();
            DrawSelectionOverlay();
            DrawLinksOverlay();
            DrawObjectToolOverlay();
        };
    }

    /// <summary>
    /// Ctrl+V (Paste): not a declarative KeyBinding like Copy/Undo/Redo/Delete — Paste needs
    /// <see cref="_lastCursorPixel"/>, which isn't naturally bindable from XAML, so it's handled directly
    /// here instead. PreviewKeyDown on the Window tunnels from the root first, so it fires regardless of
    /// which (if any) descendant currently holds keyboard focus — same reliability as this window's
    /// existing KeyBindings, none of which have needed MainWindow's own F1-specific raw Win32 hook.
    /// </summary>
    private void MapEditorWindow_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not MapEditorViewModel vm) return;

        // Tool keys B / G / M: plain letters, so never while a text box has the keyboard.
        if (Keyboard.Modifiers == ModifierKeys.None && Keyboard.FocusedElement is not System.Windows.Controls.Primitives.TextBoxBase { IsReadOnly: false })
        {
            if (e.Key == Shortcuts.BrushToolKey) { vm.SelectBrushToolCommand.Execute(null); e.Handled = true; return; }
            if (e.Key == Shortcuts.FillToolKey) { vm.SelectFillToolCommand.Execute(null); e.Handled = true; return; }
            if (e.Key == Shortcuts.SelectToolKey) { vm.SelectSelectToolCommand.Execute(null); e.Handled = true; return; }
        }

        if (e.Key != Shortcuts.PasteKey || Keyboard.Modifiers != Shortcuts.PasteModifiers) return;
        if (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase { IsReadOnly: false }) return; // Ctrl+V in a text box pastes text

        vm.PasteClipboardAt((int)_lastCursorPixel.X, (int)_lastCursorPixel.Y);
        e.Handled = true;
    }

    private void MapEditorWindow_OnClosing(object sender, CancelEventArgs e)
    {
        if (DataContext is MapEditorViewModel vm && _viewStateMapId is { } mapId) SaveMapViewState(mapId, vm);
    }

    /// <summary>Snapshots the given map's current viewport (scroll offset, zoom) and active layer into settings.json, keyed by its id — see <see cref="ZxNext.Core.Settings.MapViewState"/>'s doc comment for why this lives outside the project file.</summary>
    private void SaveMapViewState(Guid mapId, MapEditorViewModel vm)
    {
        var settings = AppSettingsStore.Load();
        settings.MapViewStates[mapId.ToString()] = new MapViewState
        {
            ScrollX = MapScrollViewer.HorizontalOffset,
            ScrollY = MapScrollViewer.VerticalOffset,
            Zoom = MapZoomTransform.ScaleX,
            ActiveLayer = vm.ActiveLayer
        };
        AppSettingsStore.Save(settings);
    }

    /// <summary>Restores a previously-saved viewport/active-layer snapshot for the given map — a no-op (keeps whatever the window currently has) for a map with no saved entry yet, e.g. a brand-new map or one never closed/switched away from before. Scroll offset is applied on a deferred dispatcher callback since ScrollViewer needs a completed layout pass against the (possibly just-changed) map's own content size before ScrollToHorizontalOffset/Vertical actually takes effect.</summary>
    private void RestoreMapViewState(Guid mapId, MapEditorViewModel vm)
    {
        var settings = AppSettingsStore.Load();
        if (!settings.MapViewStates.TryGetValue(mapId.ToString(), out var state)) return;

        var row = vm.LayerOrder.FirstOrDefault(r => r.Kind == state.ActiveLayer);
        if (row is not null) vm.SelectedLayerRow = row;

        MapZoomTransform.ScaleX = state.Zoom;
        MapZoomTransform.ScaleY = state.Zoom;
        DrawGrid(); // grid hairline thickness is scale-dependent, same as the wheel-zoom handler
        DrawSelectionOverlay();

        var scrollX = state.ScrollX;
        var scrollY = state.ScrollY;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            MapScrollViewer.ScrollToHorizontalOffset(scrollX);
            MapScrollViewer.ScrollToVerticalOffset(scrollY);
        }), DispatcherPriority.Loaded);
    }

    private void MapEditorVm_OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MapEditorViewModel.SelectedMap) && DataContext is MapEditorViewModel mapVm)
        {
            if (_viewStateMapId is { } oldId) SaveMapViewState(oldId, mapVm);
            _viewStateMapId = mapVm.SelectedMap?.Map.Id;
            if (_viewStateMapId is { } newId) RestoreMapViewState(newId, mapVm);
        }

        if (e.PropertyName is nameof(MapEditorViewModel.SelectedMap) or nameof(MapEditorViewModel.IsGridVisible))
        {
            DrawGrid();
        }
        if (e.PropertyName is nameof(MapEditorViewModel.SelectedMap) or nameof(MapEditorViewModel.ActiveLayer))
        {
            HoverOverlay.Children.Clear(); // avoid a stale highlight when switching layer/map — the next mouse move redraws it if still applicable
        }
        if (e.PropertyName is nameof(MapEditorViewModel.SelectedMap) or nameof(MapEditorViewModel.ActiveLayer) or nameof(MapEditorViewModel.GridSelection))
        {
            DrawSelectionOverlay();
        }
        if (e.PropertyName is nameof(MapEditorViewModel.SelectedMap) or nameof(MapEditorViewModel.MapPreview))
        {
            DrawLinksOverlay(); // every sprite-layer mutation (paint/erase/move/copy/delete/link/undo) already calls RenderPreview(), which changes MapPreview — piggybacking on that covers every case without a dedicated event
            DrawObjectToolOverlay(); // same piggyback: the object list this draws from only changes together with MapPreview
        }
        if (e.PropertyName is nameof(MapEditorViewModel.LinkSource) or nameof(MapEditorViewModel.IsLinkToolActive)
            or nameof(MapEditorViewModel.IsSetTypeToolActive) or nameof(MapEditorViewModel.IsSetUserByteToolActive))
        {
            DrawObjectToolOverlay();
        }
    }

    /// <summary>
    /// Draws the shared grid overlay: a barely-visible fine grid at the raw 8x8 tile pixel size, plus a
    /// brighter grid at the map's metatile cell size (MetatileGridSize*8) — one shared overlay for every
    /// layer (not per-layer), since all 3 layers occupy the same underlying cell grid. Uses Line elements
    /// (not one Rectangle per cell, as AtlasSlicerWindow's DrawGrid does) since a map can be much larger
    /// than an atlas — O(width+height) lines instead of O(width*height) rectangles.
    /// </summary>
    private void DrawGrid()
    {
        GridOverlay.Children.Clear();
        if (DataContext is not MapEditorViewModel vm || vm.SelectedMap is null || !vm.IsGridVisible) return;

        var map = vm.SelectedMap.Map;
        const int tilePixelSize = 8;
        var cellPixelSize = map.MetatileGridSize * tilePixelSize;
        var pixelWidth = map.Width * cellPixelSize;
        var pixelHeight = map.Height * cellPixelSize;
        // GridOverlay sits inside MapCanvasHost's scaled LayoutTransform, so a line's StrokeThickness (set
        // in local, pre-scale units) renders `scale` times thicker on screen than the number given — divide
        // by the current zoom so every grid line stays exactly 1 PHYSICAL pixel wide at any zoom level.
        var hairline = 1.0 / MapZoomTransform.ScaleX;

        var settings = AppSettingsStore.Load();
        DrawGridLines(pixelWidth, pixelHeight, tilePixelSize, ParseGridBrush(settings.MapEditorTileGridColorHex, Brushes.White), settings.MapEditorTileGridOpacity ?? 0.12, hairline);
        DrawGridLines(pixelWidth, pixelHeight, cellPixelSize, ParseGridBrush(settings.MapEditorCellGridColorHex, Brushes.Yellow), settings.MapEditorCellGridOpacity ?? 0.7, hairline);
    }

    private static Brush ParseGridBrush(string? colorHex, Brush fallback)
    {
        if (string.IsNullOrWhiteSpace(colorHex)) return fallback;
        try
        {
            return new SolidColorBrush((Color)ColorConverter.ConvertFromString(colorHex)!);
        }
        catch
        {
            return fallback;
        }
    }

    private void DrawGridLines(int pixelWidth, int pixelHeight, int step, Brush brush, double opacity, double strokeThickness)
    {
        for (var x = 0; x <= pixelWidth; x += step)
        {
            GridOverlay.Children.Add(new Line { X1 = x, Y1 = 0, X2 = x, Y2 = pixelHeight, Stroke = brush, StrokeThickness = strokeThickness, Opacity = opacity });
        }
        for (var y = 0; y <= pixelHeight; y += step)
        {
            GridOverlay.Children.Add(new Line { X1 = 0, Y1 = y, X2 = pixelWidth, Y2 = y, Stroke = brush, StrokeThickness = strokeThickness, Opacity = opacity });
        }
    }

    /// <summary>
    /// <see cref="ZxNext.Core.Project.ProjectState.MetatileGridSize"/> is locked up front now (New Project
    /// dialog, or MainWindow's once-per-legacy-project prompt right after load) — the only way it's still
    /// null here is a legacy project whose load-time prompt got cancelled, which leaves map creation
    /// blocked until the project is closed and reopened (accepting that prompt, or starting a fresh
    /// project, is the only way forward).
    /// </summary>
    private void NewMap_OnClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MapEditorViewModel vm) return;

        if (vm.Project.MetatileGridSize is not { } gridSize)
        {
            MessageBox.Show("This project has no metatile size set. Close and reopen the project to be asked again.",
                "New Map", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var newMapVm = new NewMapViewModel(gridSize);
        var dialog = new NewMapWindow { DataContext = newMapVm, Owner = this };
        if (dialog.ShowDialog() != true) return;

        vm.CreateMap(newMapVm.Name, newMapVm.Width, newMapVm.Height, gridSize);
    }


    private void ShowMetatilesPalette_OnClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is MapEditorViewModel vm) (vm.ShowTemplatePalette, vm.ShowSetPalette) = (false, false);
    }

    private void ShowTemplatesPalette_OnClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is MapEditorViewModel vm) vm.ShowTemplatePalette = true;
    }

    private void ShowSetsPalette_OnClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is MapEditorViewModel vm) vm.ShowSetPalette = true;
    }

    private void AddSet_OnClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MapEditorViewModel vm) return;
        var dialog = new RenameAssetWindow("wall", name => vm.IsSetNameTaken(name, null), "Another set already uses this name.", "Create") { Owner = this, Title = "New set" };
        if (dialog.ShowDialog() == true) EditSet(vm, null, dialog.NewName);
    }

    private void EditSetMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is MapEditorViewModel vm && sender is MenuItem { DataContext: AutoTileSetListItemViewModel item }) EditSet(vm, item.Set, item.Name);
    }

    private void SetList_OnMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MapEditorViewModel vm && (e.OriginalSource as FrameworkElement)?.DataContext is AutoTileSetListItemViewModel item) EditSet(vm, item.Set, item.Name);
    }

    private void EditSet(MapEditorViewModel vm, AutoTileSet? set, string name)
    {
        if (vm.EditSet(set, name) is not { } editor) return;
        var window = new AutoTileSetWindow { DataContext = editor, Owner = this };
        if (window.ShowDialog() != true) return;
        if (vm.SaveSet(editor) is { } error) MessageBox.Show(this, error, "Set", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void ReplaceWithSetMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MapEditorViewModel vm || sender is not MenuItem { DataContext: AutoTileSetListItemViewModel item }) return;
        if (item.Set.Pieces.Count == 0)
        {
            MessageBox.Show(this, "This set has no pieces yet.", "Set", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var window = new ReplaceWithSetWindow(item.Name, vm.OldMetatilesFor(item.Set)) { Owner = this };
        if (window.ShowDialog() == true) vm.ReplaceOldMetatiles(item.Set, window.Chosen.Select(c => c.Metatile).ToList());
    }

    private void RenameSetMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MapEditorViewModel vm || sender is not MenuItem { DataContext: AutoTileSetListItemViewModel item }) return;
        var dialog = new RenameAssetWindow(item.Name, name => vm.IsSetNameTaken(name, item.Set), "Another set already uses this name.") { Owner = this, Title = "Rename set" };
        if (dialog.ShowDialog() == true) vm.RenameSet(item.Set, dialog.NewName);
    }

    private void DeleteSetMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is MapEditorViewModel vm && sender is MenuItem { DataContext: AutoTileSetListItemViewModel item }) vm.DeleteSet(item.Set);
    }

    private void SaveAsTemplate_OnClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MapEditorViewModel vm || vm.GridSelection is not { } rect) return;

        var dialog = new SaveTemplateWindow($"{rect.Width}x{rect.Height}") { Owner = this };
        if (dialog.ShowDialog() != true) return;

        vm.SaveSelectionAsTemplate(dialog.TemplateName);
    }

    /// <summary>Template right-click "Rename...": asks for the new name, refusing one another template already has.</summary>
    private void RenameTemplateMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MapEditorViewModel vm || sender is not MenuItem { DataContext: MapTemplateListItemViewModel item }) return;
        var dialog = new RenameAssetWindow(item.Name, candidate => vm.IsTemplateNameTaken(candidate, item.Template),
            "Another template already uses this name.") { Owner = this, Title = "Rename template" };
        if (dialog.ShowDialog() == true) vm.RenameTemplate(item.Template, dialog.NewName);
    }

    /// <summary>Template right-click "Delete".</summary>
    private void DeleteTemplateMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is MapEditorViewModel vm && sender is MenuItem { DataContext: MapTemplateListItemViewModel item }) vm.DeleteTemplate(item.Template);
    }

    private void ResizeMap_OnClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MapEditorViewModel vm || vm.SelectedMap is null) return;

        var resizeVm = new MapResizeViewModel(vm.Project, vm.SelectedMap.Map);
        var dialog = new MapResizeWindow { DataContext = resizeVm, Owner = this };
        if (dialog.ShowDialog() != true) return;

        var plan = resizeVm.BuildPlan();
        if (plan is not null) vm.ApplyResize(plan);
    }

    private void MapCanvasHost_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not MapEditorViewModel vm || vm.SelectedMap is null) return;

        var position = e.GetPosition(MapImage);
        var pixelX = (int)position.X;
        var pixelY = (int)position.Y;

        if (vm.IsLinkToolActive)
        {
            // Click-click, not drag — takes over the click entirely so normal paint/select never also fires.
            vm.HandleLinkClick(vm.FindSpriteAt(pixelX, pixelY));
            return;
        }

        if (vm.IsSetTypeToolActive)
        {
            // Takes over the click entirely so normal paint/select never also fires, but the actual hit-test
            // and popup-open happen on the matching MouseLeftButtonUp instead (see that handler) — opening a
            // StaysOpen="False" Popup from MouseDown means its own dismiss-on-outside-click logic still has
            // this same click's pending MouseUp to evaluate, and dismisses unless that release happens to
            // land back inside the popup's bounds. Waiting for Up means the click gesture that identifies
            // the target object is already fully finished before the popup exists at all.
            return;
        }

        if (vm.IsSetUserByteToolActive)
        {
            // A real modal dialog (ShowDialog blocks) doesn't have the Popup StaysOpen dismiss-on-release
            // issue Set Type ran into, so this can open right from MouseDown like Link does.
            var hit = vm.FindSpriteAt(pixelX, pixelY);
            if (hit is not null) OpenSetUserByteDialogFor(vm, hit);
            return;
        }

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
        {
            // Eyedropper, with any tool: picks what is under the cursor into the palette, changes nothing on the map.
            vm.PickAt(pixelX, pixelY);
            e.Handled = true;
            return;
        }

        if (vm.IsFillToolActive)
        {
            // Decided on release: a drag that left the start cell becomes a rectangle fill, anything else a
            // connected-area fill (see MapCanvasHost_OnMouseMove / FinishFillGesture).
            _fillPressPixel = new Point(pixelX, pixelY);
            MapCanvasHost.CaptureMouse();
            return;
        }

        if (vm.IsSelectToolActive)
        {
            StartSelectDrag(vm, pixelX, pixelY);
            MapCanvasHost.CaptureMouse();
            return;
        }

        // Not Alt: plain paint/erase — any leftover selection from an earlier Alt-drag no longer applies once
        // the user goes back to painting, so drop it unconditionally rather than requiring an explicit
        // "click outside it to deselect" step.
        vm.ClearSelection();

        // Stamping a template is click-only, same reasoning as Sprite placement (see the MouseMove handler's
        // own comment on this): never enters the drag-paint flow below, so a drag across the canvas can't
        // repeat-stamp it once per cell crossed. Random on: the template paints cell by cell like a metatile.
        if (vm.IsGridLayerActive && vm.SelectedPaletteTemplate is not null && !vm.IsRandomPaintEffective && !Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            vm.StampTemplateAt(pixelX, pixelY);
            UpdateHoverHighlight(vm, pixelX, pixelY);
            return;
        }

        _isDrawing = true;
        // BeginStroke() must run BEFORE CaptureMouse(): capturing the mouse makes WPF re-synchronize
        // hit-testing, which can re-enter with a synthetic MouseMove for the same position before this
        // method continues — if that happens after BeginStroke() (as it did previously), that reentrant
        // paint captures the first cell's undo value correctly, but the BeginStroke() call right after
        // wipes it out again, and the repeat PaintOrEraseAt below then no-ops (cell already holds the new
        // value) — losing the very first cell's undo entry. Reordering means any reentrant call already
        // sees cleared stroke state and records the original value itself.
        vm.BeginStroke();
        MapCanvasHost.CaptureMouse();

        // Ctrl+LMB force-erases on whichever layer is active. Shift+LMB snaps a new sprite placement to the
        // tile grid — a separate modifier from Ctrl since Ctrl already means "erase" (holding both would
        // just erase, snapping has no chance to apply).
        var forceErase = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var snapToGrid = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        vm.PaintOrEraseAt(pixelX, pixelY, snapToGrid: snapToGrid, forceErase: forceErase);
        if (vm.IsGridLayerActive)
        {
            var cellSize = GetCellPixelSize(vm);
            _strokeStartCell = (FloorDivCell(pixelX, cellSize), FloorDivCell(pixelY, cellSize));
            _strokeLastCell = _strokeStartCell.Value;
            _strokeAxis = StrokeAxis.None;
        }
        UpdateHoverHighlight(vm, pixelX, pixelY);
    }

    /// <summary>
    /// Click handler for one entry in <see cref="SetTypePopup"/> (bound to <see cref="MapEditorViewModel.ObjectTypePalette"/>,
    /// including the "(none)" sentinel to clear a type). <see cref="_setTypePopupTarget"/> null means the
    /// popup was opened in batch mode (<see cref="ObjectActionPopup_SetType_OnClick"/>'s selection branch,
    /// via <see cref="MapEditorViewModel.BuildSetTypePopupItemsForSelection"/>) — the pick then applies to
    /// every placement in <see cref="MapEditorViewModel.SelectedSprites"/> at once, overwriting whatever
    /// type each one already had, instead of just one object. Closes the popup either way; the Set Type
    /// TOOL (armed via its toolbar button, unrelated to this batch path) stays armed for the next click.
    /// </summary>
    private void SetTypePopupItem_OnClick(object sender, RoutedEventArgs e)
    {
        SetTypePopup.IsOpen = false;
        if (DataContext is not MapEditorViewModel vm) return;
        if (((Button)sender).Tag is not ObjectType type) return;

        if (_setTypePopupTarget is null)
        {
            vm.ApplyObjectTypeToSelection(type);
            return;
        }

        vm.ApplyObjectType(_setTypePopupTarget, type);
        _setTypePopupTarget = null;
    }

    private void MapCanvasHost_OnMouseMove(object sender, MouseEventArgs e)
    {
        if (DataContext is not MapEditorViewModel vm) return;

        var position = e.GetPosition(MapImage);
        var pixelX = (int)position.X;
        var pixelY = (int)position.Y;

        _lastCursorPixel = new Point(pixelX, pixelY);
        UpdateCursorPositionText(vm, pixelX, pixelY);

        // Fill tool: once the press leaves its start cell it turns into a marquee for a rectangle fill.
        if (_fillPressPixel is { } press && _selectDragMode == SelectDragMode.None && e.LeftButton == MouseButtonState.Pressed
            && vm.SelectedMap is not null)
        {
            var cellSize = GetCellPixelSize(vm);
            if (FloorDivCell(pixelX, cellSize) != FloorDivCell((int)press.X, cellSize) || FloorDivCell(pixelY, cellSize) != FloorDivCell((int)press.Y, cellSize))
            {
                vm.ClearSelection();
                _selectDragMode = SelectDragMode.Marquee;
                _dragStartPixel = press;
            }
        }

        if (_selectDragMode != SelectDragMode.None)
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                _dragCurrentPixel = new Point(pixelX, pixelY);
                DrawSelectionOverlay();
            }
            return;
        }

        if (vm.IsSelectToolActive)
        {
            HoverOverlay.Children.Clear(); // hovering with Alt held (not yet dragging) would start a selection, not paint/erase — no paint/erase preview to show
            return;
        }

        UpdateHoverHighlight(vm, pixelX, pixelY);

        if (!_isDrawing || e.LeftButton != MouseButtonState.Pressed) return;

        var forceErase = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);

        // Sprite placement is click-only by design (no drag-stamping) — unless Ctrl is held, which
        // switches the drag into erase mode (Ctrl+LMB delete).
        if (vm.ActiveLayer == MapLayerKind.Sprites && !forceErase) return;

        if (vm.IsGridLayerActive && _strokeStartCell is { } start)
        {
            var cellSize = GetCellPixelSize(vm);
            var col = FloorDivCell(pixelX, cellSize);
            var row = FloorDivCell(pixelY, cellSize);
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {
                // Shift: the first move away from the start cell picks the axis, then the brush stays on that row or column.
                if (_strokeAxis == StrokeAxis.None && (col, row) != start)
                    _strokeAxis = Math.Abs(col - start.Col) >= Math.Abs(row - start.Row) ? StrokeAxis.Horizontal : StrokeAxis.Vertical;
                if (_strokeAxis == StrokeAxis.Horizontal) row = start.Row;
                else if (_strokeAxis == StrokeAxis.Vertical) col = start.Col;
            }
            else
            {
                _strokeAxis = StrokeAxis.None;
            }
            if ((col, row) == _strokeLastCell) return;
            vm.PaintCellLine(_strokeLastCell.Col, _strokeLastCell.Row, col, row, forceErase);
            _strokeLastCell = (col, row);
            return;
        }

        vm.PaintOrEraseAt(pixelX, pixelY, snapToGrid: Keyboard.Modifiers.HasFlag(ModifierKeys.Shift), forceErase: forceErase);
    }

    private int GetCellPixelSize(MapEditorViewModel vm) => vm.SelectedMap!.Map.MetatileGridSize * 8;

    /// <summary>Floor division that behaves correctly for a negative pixel (e.g. a drag that momentarily crosses above/left of the canvas edge) — plain integer division truncates toward zero instead, which would misclassify the cell just before 0.</summary>
    private static int FloorDivCell(int pixel, int cellSize) => (int)Math.Floor(pixel / (double)cellSize);

    /// <summary>Starts an Alt-driven select/move drag: a click that lands inside the CURRENT selection begins a Move (Alt+Shift held at drop = Copy instead); any other click starts a new marquee rectangle, clearing whatever was selected before.</summary>
    private void StartSelectDrag(MapEditorViewModel vm, int pixelX, int pixelY)
    {
        bool insideSelection;
        if (vm.ActiveLayer == MapLayerKind.Sprites)
        {
            insideSelection = vm.IsPixelInSpriteSelection(pixelX, pixelY);
        }
        else
        {
            var cellSize = GetCellPixelSize(vm);
            insideSelection = vm.IsCellInGridSelection(FloorDivCell(pixelX, cellSize), FloorDivCell(pixelY, cellSize));
        }

        _selectDragMode = insideSelection ? SelectDragMode.Move : SelectDragMode.Marquee;
        _dragStartPixel = new Point(pixelX, pixelY);
        _dragCurrentPixel = _dragStartPixel;

        if (_selectDragMode == SelectDragMode.Marquee) vm.ClearSelection();
        DrawSelectionOverlay();
    }

    /// <summary>Commits the drag started by StartSelectDrag: a Marquee drag becomes the new selection (grid cell-rect or sprite bbox-intersection); a Move drag applies the delta via MoveGridSelection/MoveSpriteSelection (Copy instead of Move when Shift is ALSO held at drop time — Alt got us into select mode in the first place, Shift on top of it means copy — read at the moment of release, not latched at drag-start, so the user can decide mid-drag).</summary>
    private void EndSelectDrag(MapEditorViewModel vm)
    {
        if (_selectDragMode == SelectDragMode.None) return;

        var startX = (int)_dragStartPixel.X;
        var startY = (int)_dragStartPixel.Y;
        var curX = (int)_dragCurrentPixel.X;
        var curY = (int)_dragCurrentPixel.Y;

        if (_selectDragMode == SelectDragMode.Marquee)
        {
            if (vm.ActiveLayer == MapLayerKind.Sprites)
            {
                vm.SetSpriteSelectionFromRect(startX, startY, curX, curY);
            }
            else
            {
                var cellSize = GetCellPixelSize(vm);
                vm.SetGridSelection(FloorDivCell(startX, cellSize), FloorDivCell(startY, cellSize), FloorDivCell(curX, cellSize), FloorDivCell(curY, cellSize));
            }
        }
        else
        {
            var isCopy = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            if (vm.ActiveLayer == MapLayerKind.Sprites)
            {
                vm.MoveSpriteSelection(curX - startX, curY - startY, isCopy);
            }
            else
            {
                var cellSize = GetCellPixelSize(vm);
                var deltaCols = FloorDivCell(curX, cellSize) - FloorDivCell(startX, cellSize);
                var deltaRows = FloorDivCell(curY, cellSize) - FloorDivCell(startY, cellSize);
                vm.MoveGridSelection(deltaCols, deltaRows, isCopy);
            }
        }

        _selectDragMode = SelectDragMode.None;
        DrawSelectionOverlay();
    }

    /// <summary>
    /// Draws the Select tool's overlay: a live marquee rectangle while dragging out a new selection, the
    /// committed selection shifted by the live delta while dragging a Move, or (the idle case) just the
    /// committed selection as-is — one rectangle for the grid-cell selection, or one per selected sprite.
    /// </summary>
    private void DrawSelectionOverlay()
    {
        SelectionOverlay.Children.Clear();
        if (DataContext is not MapEditorViewModel vm || vm.SelectedMap is null) return;

        var thickness = 1.0 / MapZoomTransform.ScaleX;

        if (_selectDragMode == SelectDragMode.Marquee)
        {
            if (vm.ActiveLayer == MapLayerKind.Sprites)
            {
                var x0 = Math.Min(_dragStartPixel.X, _dragCurrentPixel.X);
                var y0 = Math.Min(_dragStartPixel.Y, _dragCurrentPixel.Y);
                var x1 = Math.Max(_dragStartPixel.X, _dragCurrentPixel.X);
                var y1 = Math.Max(_dragStartPixel.Y, _dragCurrentPixel.Y);
                DrawSelectionRect(x0, y0, x1 - x0, y1 - y0, thickness);
            }
            else
            {
                var cellSize = GetCellPixelSize(vm);
                var rect = CellRect.Normalized(
                    FloorDivCell((int)_dragStartPixel.X, cellSize), FloorDivCell((int)_dragStartPixel.Y, cellSize),
                    FloorDivCell((int)_dragCurrentPixel.X, cellSize), FloorDivCell((int)_dragCurrentPixel.Y, cellSize));
                DrawSelectionRect(rect.Col0 * cellSize, rect.Row0 * cellSize, rect.Width * cellSize, rect.Height * cellSize, thickness);
            }
            return;
        }

        double deltaX = 0, deltaY = 0;
        if (_selectDragMode == SelectDragMode.Move)
        {
            if (vm.ActiveLayer == MapLayerKind.Sprites)
            {
                deltaX = _dragCurrentPixel.X - _dragStartPixel.X;
                deltaY = _dragCurrentPixel.Y - _dragStartPixel.Y;
            }
            else
            {
                var cellSize = GetCellPixelSize(vm);
                deltaX = (FloorDivCell((int)_dragCurrentPixel.X, cellSize) - FloorDivCell((int)_dragStartPixel.X, cellSize)) * cellSize;
                deltaY = (FloorDivCell((int)_dragCurrentPixel.Y, cellSize) - FloorDivCell((int)_dragStartPixel.Y, cellSize)) * cellSize;
            }
        }

        if (vm.ActiveLayer == MapLayerKind.Sprites)
        {
            foreach (var sprite in vm.SelectedSprites)
            {
                var (boxLeft, boxTop, boxWidth, boxHeight) = vm.BoxOf(sprite);
                DrawSelectionRect(sprite.X + deltaX + boxLeft, sprite.Y + deltaY + boxTop, boxWidth, boxHeight, thickness);
            }
        }
        else if (vm.GridSelection is { } gridRect)
        {
            var cellSize = GetCellPixelSize(vm);
            DrawSelectionRect(gridRect.Col0 * cellSize + deltaX, gridRect.Row0 * cellSize + deltaY, gridRect.Width * cellSize, gridRect.Height * cellSize, thickness);
        }
    }

    private void DrawSelectionRect(double x, double y, double width, double height, double thickness)
    {
        var rect = new Rectangle
        {
            Width = Math.Max(0, width),
            Height = Math.Max(0, height),
            Stroke = Brushes.DeepSkyBlue,
            StrokeThickness = thickness,
            StrokeDashArray = [4, 2],
            Fill = new SolidColorBrush(Color.FromArgb(40, 0, 150, 255))
        };
        Canvas.SetLeft(rect, x);
        Canvas.SetTop(rect, y);
        SelectionOverlay.Children.Add(rect);
    }

    /// <summary>
    /// Draws the shared candidate-highlight overlay for the Link, Set Type, and Set User Byte tools: while
    /// any of them is armed, every object on the Sprite layer gets a gray bounding box (they're all
    /// clickable), and, for Link only, once the first click has picked object A, its box is redrawn green on
    /// top (the other two tools have no equivalent "half-done" state since each click is independent).
    /// Deliberately a separate canvas from <see cref="HoverOverlay"/> (which MapCanvasHost_OnMouseMove's
    /// UpdateHoverHighlight clears unconditionally on every mouse move) and from <see cref="SelectionOverlay"/>
    /// (the ordinary Alt-drag marquee/move selection, which none of these tools use, clicks are intercepted
    /// before that path even runs) so a highlight doesn't flicker away as the mouse moves.
    /// </summary>
    private void DrawObjectToolOverlay()
    {
        ObjectToolOverlay.Children.Clear();
        if (DataContext is not MapEditorViewModel vm || vm.SelectedMap is null) return;
        if (!vm.IsLinkToolActive && !vm.IsSetTypeToolActive && !vm.IsSetUserByteToolActive) return;
        if (!vm.SelectedMap.Map.SpriteLayerVisible) return;

        foreach (var sprite in vm.SelectedMap.Map.SpriteLayer)
        {
            DrawObjectOverlayRect(sprite.X, sprite.Y, Brushes.Gray, Color.FromArgb(50, 128, 128, 128));
        }

        if (vm.IsLinkToolActive && vm.LinkSource is { } source)
        {
            DrawObjectOverlayRect(source.X, source.Y, Brushes.LimeGreen, Color.FromArgb(90, 0, 255, 0));
        }
    }

    private void DrawObjectOverlayRect(int x, int y, Brush stroke, Color fill)
    {
        var rect = new Rectangle
        {
            Width = MapEditorViewModel.SpritePixelSize,
            Height = MapEditorViewModel.SpritePixelSize,
            Stroke = stroke,
            StrokeThickness = 1.0 / MapZoomTransform.ScaleX,
            Fill = new SolidColorBrush(fill)
        };
        Canvas.SetLeft(rect, x);
        Canvas.SetTop(rect, y);
        ObjectToolOverlay.Children.Add(rect);
    }

    /// <summary>Draws one arrowed line per active <see cref="SpritePlacement.LinkedPlacementId"/> on the current map's Sprite layer, center-to-center. A reciprocal pair (A links to B AND B links to A) is offset apart perpendicular to the line so both directions stay visible instead of overlapping into one line.</summary>
    private void DrawLinksOverlay()
    {
        LinksOverlay.Children.Clear();
        if (DataContext is not MapEditorViewModel vm || vm.SelectedMap is null) return;

        var map = vm.SelectedMap.Map;
        if (!map.SpriteLayerVisible) return;

        const int half = MapEditorViewModel.SpritePixelSize / 2;
        var thickness = 1.5 / MapZoomTransform.ScaleX;
        var placementById = map.SpriteLayer.ToDictionary(p => p.Id);

        foreach (var placement in map.SpriteLayer)
        {
            if (placement.LinkedPlacementId is not { } targetId) continue;
            if (!placementById.TryGetValue(targetId, out var target)) continue; // dangling ref should never happen (delete/resize both clean these up) — never let the overlay crash over it

            var isReciprocal = target.LinkedPlacementId == placement.Id;
            DrawLinkLine(placement.X + half, placement.Y + half, target.X + half, target.Y + half, isReciprocal, thickness);
        }
    }

    private void DrawLinkLine(double x0, double y0, double x1, double y1, bool offsetApart, double thickness)
    {
        var dx = x1 - x0;
        var dy = y1 - y0;
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length < 0.001) return; // self-referential after some other edit — nothing meaningful to draw

        var ux = dx / length;
        var uy = dy / length;

        double offsetX = 0, offsetY = 0;
        if (offsetApart)
        {
            const double reciprocalGap = 3;
            offsetX = -uy * reciprocalGap;
            offsetY = ux * reciprocalGap;
        }

        var startX = x0 + offsetX;
        var startY = y0 + offsetY;
        var endX = x1 + offsetX;
        var endY = y1 + offsetY;

        LinksOverlay.Children.Add(new Line { X1 = startX, Y1 = startY, X2 = endX, Y2 = endY, Stroke = Brushes.Cyan, StrokeThickness = thickness });

        const double arrowLength = 6;
        const double arrowSpread = 4;
        var baseX = endX - ux * arrowLength;
        var baseY = endY - uy * arrowLength;
        var perpX = -uy * arrowSpread;
        var perpY = ux * arrowSpread;

        LinksOverlay.Children.Add(new Polygon
        {
            Points = new PointCollection { new Point(endX, endY), new Point(baseX + perpX, baseY + perpY), new Point(baseX - perpX, baseY - perpY) },
            Fill = Brushes.Cyan
        });
    }

    /// <summary>
    /// Highlights whatever a click would do right now (never called while Alt is held — see the caller):
    /// while Shift is held on the Sprite layer, shows a GREEN box at the snapped position a new sprite
    /// would land at (matches PaintOrEraseAt's own snapToGrid rounding exactly). Otherwise, while Ctrl
    /// (force-erase) is held, shows a RED box around whatever would be erased — the sprite under the
    /// cursor on the Sprite layer, or the metatile cell under the cursor on a grid layer. Makes it possible
    /// to see exactly what a click will affect before clicking, since neither sprites nor individual cells
    /// have any other visible bounding box.
    /// </summary>
    private void UpdateHoverHighlight(MapEditorViewModel vm, int pixelX, int pixelY)
    {
        HoverOverlay.Children.Clear();
        if (vm.SelectedMap is null) return;

        // Armed with EITHER palette: the objects tab leaves SelectedPaletteSprite null, and checking only
        // that one is what made the snap preview vanish while placing an object.
        var armedForPlacement = vm.IsObjectPaletteActive ? vm.SelectedPaletteObject is not null : vm.SelectedPaletteSprite is not null;
        if (vm.ActiveLayer == MapLayerKind.Sprites &&
            Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && armedForPlacement)
        {
            var snapX = pixelX / MapEditorViewModel.TileSnapSize * MapEditorViewModel.TileSnapSize;
            var snapY = pixelY / MapEditorViewModel.TileSnapSize * MapEditorViewModel.TileSnapSize;
            // The armed object's own footprint, so the preview matches what the click will actually drop.
            var (previewLeft, previewTop, previewWidth, previewHeight) = vm.IsObjectPaletteActive && vm.SelectedPaletteObject is { } armed
                ? armed.Definition.MeasureBounds()
                : (0, 0, MapEditorViewModel.SpritePixelSize, MapEditorViewModel.SpritePixelSize);
            DrawHighlightRect(snapX + previewLeft, snapY + previewTop, previewWidth, previewHeight, Brushes.LimeGreen, Color.FromArgb(80, 0, 255, 0));
            return;
        }

        // Fill tool: just the clicked cell, red while Ctrl (fill with blank) is held.
        if (vm.IsFillToolActive)
        {
            var map = vm.SelectedMap.Map;
            var cellPixelSize = map.MetatileGridSize * 8;
            var col = pixelX / cellPixelSize;
            var row = pixelY / cellPixelSize;
            if (pixelX < 0 || pixelY < 0 || col >= map.Width || row >= map.Height) return;
            var erase = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            DrawHighlightRect(col * cellPixelSize, row * cellPixelSize, cellPixelSize, cellPixelSize,
                erase ? Brushes.Red : Brushes.DodgerBlue, erase ? Color.FromArgb(64, 255, 0, 0) : Color.FromArgb(80, 30, 144, 255));
            return;
        }

        // Template stamp ghost: the footprint that will be written on click, same "shown whenever ready,
        // Ctrl bypasses to the erase preview instead" shape as the sprite-placement preview above.
        if (vm.IsGridLayerActive && vm.SelectedPaletteTemplate is not null && !vm.IsRandomPaintEffective && !Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            var template = vm.SelectedPaletteTemplate.Template;
            var map = vm.SelectedMap.Map;
            var cellPixelSize = map.MetatileGridSize * 8;
            var col = pixelX / cellPixelSize;
            var row = pixelY / cellPixelSize;
            if (pixelX < 0 || pixelY < 0 || col >= map.Width || row >= map.Height) return;
            DrawHighlightRect(col * cellPixelSize, row * cellPixelSize, template.Width * cellPixelSize, template.Height * cellPixelSize, Brushes.DodgerBlue, Color.FromArgb(80, 30, 144, 255));
            return;
        }

        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return; // no separate Erase tool anymore — the erase preview only makes sense while Ctrl is actually held

        if (vm.ActiveLayer == MapLayerKind.Sprites)
        {
            var hit = vm.FindSpriteAt(pixelX, pixelY);
            if (hit is null) return;
            var (hitLeft, hitTop, hitWidth, hitHeight) = vm.BoxOf(hit);
            DrawHighlightRect(hit.X + hitLeft, hit.Y + hitTop, hitWidth, hitHeight, Brushes.Red, Color.FromArgb(64, 255, 0, 0));
        }
        else
        {
            var map = vm.SelectedMap.Map;
            var cellPixelSize = map.MetatileGridSize * 8;
            var col = pixelX / cellPixelSize;
            var row = pixelY / cellPixelSize;
            if (pixelX < 0 || pixelY < 0 || col >= map.Width || row >= map.Height) return;
            DrawHighlightRect(col * cellPixelSize, row * cellPixelSize, cellPixelSize, cellPixelSize, Brushes.Red, Color.FromArgb(64, 255, 0, 0));
        }
    }

    /// <summary>
    /// Live cursor-position readout under the canvas: raw map pixel X/Y, plus the metatile cell (col,row) —
    /// only when the map actually uses metatiles (GridSize>1) — and the raw 8x8 tile cell (col,row), both in
    /// their own grid units rather than pixels. At GridSize=1 there is no separate metatile concept (one cell
    /// IS one tile), so the Metatile segment is omitted entirely rather than duplicating the Tile segment.
    /// </summary>
    private void UpdateCursorPositionText(MapEditorViewModel vm, int pixelX, int pixelY)
    {
        if (vm.SelectedMap is null)
        {
            CursorPositionText.Text = "";
            return;
        }

        var map = vm.SelectedMap.Map;
        var tileCol = FloorDivCell(pixelX, 8);
        var tileRow = FloorDivCell(pixelY, 8);

        var text = $"X: {pixelX}  Y: {pixelY}";
        if (map.MetatileGridSize > 1)
        {
            var cellSize = GetCellPixelSize(vm);
            var metaCol = FloorDivCell(pixelX, cellSize);
            var metaRow = FloorDivCell(pixelY, cellSize);
            text += $"    Metatile: ({metaCol}, {metaRow})";
        }
        text += $"    Tile: ({tileCol}, {tileRow})";
        if (vm.DescribeAt(pixelX, pixelY) is { } under) text += $"    {under}";

        CursorPositionText.Text = text;
        UpdateObjectDescriptionHint(vm, pixelX, pixelY);
    }

    private ToolTip? _descriptionHint;

    /// <summary>In: map pixel under the cursor. Shows the placed object's description next to the cursor; hidden otherwise or while a mouse button is held.</summary>
    private void UpdateObjectDescriptionHint(MapEditorViewModel vm, int pixelX, int pixelY)
    {
        var anyButton = Mouse.LeftButton == MouseButtonState.Pressed || Mouse.RightButton == MouseButtonState.Pressed || Mouse.MiddleButton == MouseButtonState.Pressed;
        var description = anyButton ? null : vm.ObjectDescriptionAt(pixelX, pixelY);
        if (description is null)
        {
            HideObjectDescriptionHint();
            return;
        }

        _descriptionHint ??= new ToolTip
        {
            Placement = System.Windows.Controls.Primitives.PlacementMode.Relative,
            PlacementTarget = MapCanvasHost,
            MaxWidth = 360,
            Content = new TextBlock { TextWrapping = TextWrapping.Wrap }
        };
        ((TextBlock)_descriptionHint.Content).Text = description;
        var position = Mouse.GetPosition(MapCanvasHost);
        _descriptionHint.HorizontalOffset = position.X + 16;
        _descriptionHint.VerticalOffset = position.Y + 16;
        _descriptionHint.IsOpen = true;
    }

    private void HideObjectDescriptionHint()
    {
        if (_descriptionHint is not null) _descriptionHint.IsOpen = false;
    }

    private void MapCanvasHost_OnMouseLeave(object sender, MouseEventArgs e)
    {
        CursorPositionText.Text = "";
        HideObjectDescriptionHint();
    }

    private void DrawHighlightRect(int x, int y, int width, int height, Brush stroke, Color fill)
    {
        var highlight = new Rectangle
        {
            Width = width,
            Height = height,
            Stroke = stroke,
            StrokeThickness = 1.0 / MapZoomTransform.ScaleX, // same "stays 1 physical pixel at any zoom" fix as DrawGrid's hairline
            Fill = new SolidColorBrush(fill)
        };
        Canvas.SetLeft(highlight, x);
        Canvas.SetTop(highlight, y);
        HoverOverlay.Children.Add(highlight);
    }

    private void MapCanvasHost_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MapEditorViewModel vm && vm.IsSetTypeToolActive)
        {
            var position = e.GetPosition(MapImage);
            var hit = vm.FindSpriteAt((int)position.X, (int)position.Y);
            if (hit is not null) OpenSetTypePopupFor(vm, hit);
            return;
        }

        if (_fillPressPixel is not null && DataContext is MapEditorViewModel fillVm)
        {
            FinishFillGesture(fillVm);
            return;
        }

        EndDrawing();
    }

    /// <summary>Fill tool release. A drag commits its rectangle as the selection and fills it; a click fills the connected area under the press, with Shift every same cell of the layer. Ctrl fills with blank.</summary>
    private void FinishFillGesture(MapEditorViewModel vm)
    {
        if (_fillPressPixel is not { } press) return;
        _fillPressPixel = null;
        var erase = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (_selectDragMode == SelectDragMode.Marquee)
        {
            EndSelectDrag(vm);
            vm.FillGridSelection(erase);
        }
        else
        {
            vm.FloodFillAt((int)press.X, (int)press.Y, erase, everywhere: Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        }
        MapCanvasHost.ReleaseMouseCapture();
    }

    private void MapCanvasHost_OnLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isDrawing || _selectDragMode != SelectDragMode.None || _fillPressPixel is not null) EndDrawing();
    }

    /// <summary>
    /// Right-click-on-an-object popup (Set User Byte / Link / Set Type) for the Sprites layer — a
    /// one-shot alternative to arming a tool via its toolbar button and clicking. Only offered when no
    /// tool is already armed (an armed tool already owns left-click handling for this purpose; right-click
    /// deliberately stays out of its way rather than opening on top of it). Opened from Up, not Down — see
    /// <see cref="ObjectActionPopup"/>'s own XAML comment for why.
    /// </summary>
    private void MapCanvasHost_OnMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void MapCanvasHost_OnMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not MapEditorViewModel vm || vm.SelectedMap is null) return;

        // Right-click drops the selection, so a new area (even inside the old one) can be selected and
        // picking another metatile/template no longer refills the old area. Shift+right-click keeps the
        // selection and opens its batch menu / attribute dialog instead.
        var hasSelection = vm.GridSelection is not null || vm.SelectedSprites.Count > 0;
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        if (hasSelection && !shift)
        {
            vm.ClearSelection();
            return;
        }

        if (vm.ActiveLayer == MapLayerKind.Sprites)
        {
            if (vm.IsLinkToolActive || vm.IsSetTypeToolActive || vm.IsSetUserByteToolActive) return;

            // A marquee selection active beats hit-testing a single object: ANY right-click while the
            // Sprites layer has a non-empty SelectedSprites opens the popup in batch mode, so "select a
            // rectangle, right-click inside it, pick a type" applies to the whole group at once — not just
            // whichever one object happens to be directly under the cursor.
            if (vm.SelectedSprites.Count > 0)
            {
                _objectActionPopupTarget = null;
                _objectActionPopupIsBatch = true;
                ObjectActionPopupLinkButton.Visibility = Visibility.Collapsed;
                ObjectActionPopup.IsOpen = true;
                return;
            }

            var position = e.GetPosition(MapImage);
            _objectActionPopupTarget = vm.FindSpriteAt((int)position.X, (int)position.Y);
            if (_objectActionPopupTarget is null) return;

            _objectActionPopupIsBatch = false;
            ObjectActionPopupLinkButton.Visibility = Visibility.Visible;
            ObjectActionPopup.IsOpen = true;
            return;
        }

        // GridSize=1 only: 2x2/4x4 metatiles carry their own baked-in per-cell attributes, set once in the
        // Metatile Editor — there's nothing to edit per placed cell there. 8bpp has no attribute concept at all.
        if (vm.ActiveLayer == MapLayerKind.Tilemap && vm.SelectedMap.Map.MetatileGridSize == 1)
        {
            OpenCellAttributeDialogAt(vm, e.GetPosition(MapImage));
        }
    }

    /// <summary>
    /// Right-click "edit this cell" for a GridSize=1 map's Tilemap layer — resolves WHICH TILE occupies
    /// the clicked cell from its metatile (always the tile's own fixed default, see MapGridLayer's doc
    /// comment), but pre-fills Mirror/Rotate/PaletteSlotOverride by unpacking that cell's own
    /// <see cref="ZxNext.Core.Model.MapGridLayer.CellAttributes"/> byte, NOT from the metatile's cell (which
    /// never carries a real one). A no-op on an untouched/erased cell (its reserved Blank metatile is not a
    /// real, editable tile) or one whose tile no longer exists.
    ///
    /// If the map currently has an active grid selection, editing here automatically targets every cell in
    /// that selection instead of just the clicked one — see
    /// <see cref="MapEditorViewModel.GetSelectionAttributeSummary"/>/<see cref="MapEditorViewModel.ApplyCellAttributesToSelection"/>.
    /// Palette slot override is never part of that — it always applies to just this one cell, via
    /// <see cref="MapEditorViewModel.ApplyCellAttributes"/>, exactly as before that feature existed.
    /// </summary>
    private void OpenCellAttributeDialogAt(MapEditorViewModel vm, Point position)
    {
        var cellIndex = vm.FindGridCellIndexAt((int)position.X, (int)position.Y);
        if (cellIndex is null) return;

        var metatile = vm.GetTilemapCellMetatile(cellIndex.Value);
        if (metatile is null || metatile.IsReservedBlank) return;

        var tileAsset = vm.Project.Assets.FirstOrDefault(a => a.Id == metatile.Cells[0].TileAssetId);
        var (mirrorX, mirrorY, rotate, paletteOverride) = CellAttributePacking.Unpack(vm.SelectedMap!.Map.TilemapLayer.CellAttributes[cellIndex.Value]);
        var attributes = new MetatileCellViewModel(vm.Project, isFourBpp: true)
        {
            TileAsset = tileAsset,
            MirrorX = mirrorX,
            MirrorY = mirrorY,
            Rotate = rotate,
            PaletteSlotOverride = paletteOverride
        };

        var dialog = new CellAttributeWindow(attributes, vm.GridSelection is not null, vm.GetSelectionAttributeSummary) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        if (dialog.ApplyToSelection)
        {
            vm.ApplyCellAttributesToSelection(dialog.MirrorXResult, dialog.MirrorYResult, dialog.RotateResult);
        }
        else
        {
            vm.ApplyCellAttributes(cellIndex.Value, dialog.Attributes);
        }
    }

    private void ObjectActionPopup_SetUserByte_OnClick(object sender, RoutedEventArgs e)
    {
        ObjectActionPopup.IsOpen = false;
        if (DataContext is not MapEditorViewModel vm) return;

        if (_objectActionPopupIsBatch)
        {
            OpenSetUserByteDialogForSelection(vm);
            return;
        }

        if (_objectActionPopupTarget is null) return;
        OpenSetUserByteDialogFor(vm, _objectActionPopupTarget);
        _objectActionPopupTarget = null;
    }

    /// <summary>
    /// Right-click "Object Data..." — the extended per-object bytes (palette, width, height). In batch
    /// mode the dialog is pre-filled from the first selected object (just a starting point for a mixed
    /// selection, same convention as the batch Set User Byte flow) and applied to every selected object.
    /// </summary>
    private void ObjectActionPopup_ObjectData_OnClick(object sender, RoutedEventArgs e)
    {
        ObjectActionPopup.IsOpen = false;
        if (DataContext is not MapEditorViewModel vm) return;

        if (_objectActionPopupIsBatch)
        {
            if (vm.SelectedSprites.Count == 0) return;

            var first = vm.SelectedSprites[0];
            var batchDialog = new ObjectDataWindow(vm.InheritedSizeOf(first), first.WidthOverride, first.HeightOverride,
                vm.SelectedSprites.Count) { Owner = this };
            if (batchDialog.ShowDialog() == true)
            {
                vm.ApplyObjectDataToSelection(batchDialog.WidthResult, batchDialog.HeightResult);
            }
            return;
        }

        if (_objectActionPopupTarget is not { } target) return;
        _objectActionPopupTarget = null;

        var dialog = new ObjectDataWindow(vm.InheritedSizeOf(target), target.WidthOverride, target.HeightOverride) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            vm.ApplyObjectData(target, dialog.WidthResult, dialog.HeightResult);
        }
    }

    private void ObjectActionPopup_Link_OnClick(object sender, RoutedEventArgs e)
    {
        ObjectActionPopup.IsOpen = false;
        // Hidden in batch mode (see MapCanvasHost_OnMouseRightButtonUp) since linking is pairwise — this
        // guard is just defense in depth in case the click still gets through somehow.
        if (DataContext is not MapEditorViewModel vm || _objectActionPopupIsBatch || _objectActionPopupTarget is null) return;

        // Pre-selects the right-clicked object as the Link source, same as a first left-click after
        // arming the Link button would — HandleLinkClick already deactivates the tool again once the
        // second object is clicked, so this never lingers as a persistent "mode" the toolbar button's
        // own batch flow does; it's just the same one required "waiting for object B" step.
        vm.ClearSelection();
        vm.IsLinkToolActive = true;
        vm.LinkSource = _objectActionPopupTarget;
        _objectActionPopupTarget = null;
    }

    private void ObjectActionPopup_SetType_OnClick(object sender, RoutedEventArgs e)
    {
        ObjectActionPopup.IsOpen = false;
        if (DataContext is not MapEditorViewModel vm) return;

        if (_objectActionPopupIsBatch)
        {
            _setTypePopupTarget = null;
            vm.BuildSetTypePopupItemsForSelection();
            SetTypePopup.IsOpen = true;
            return;
        }

        if (_objectActionPopupTarget is null) return;
        OpenSetTypePopupFor(vm, _objectActionPopupTarget);
        _objectActionPopupTarget = null;
    }

    /// <summary>Shared by the Set User Byte tool's normal armed-click flow and the right-click one-shot popup — deliberately does NOT touch <see cref="MapEditorViewModel.IsSetUserByteToolActive"/> itself, so calling this from the right-click path never arms/leaves the toolbar button's batch mode active.</summary>
    private void OpenSetUserByteDialogFor(MapEditorViewModel vm, SpritePlacement target)
    {
        // The object's own type's subtypes drive the dialog's subtype picker; with no type (or a type
        // with no subtypes) it just hides that part and stays the plain number/bits editor it was.
        var dialog = new UserByteWindow(target.UserByte, vm.TypeOf(target)?.Subtypes) { Owner = this };
        if (dialog.ShowDialog() == true) vm.ApplyUserByte(target, dialog.Value);
    }

    /// <summary>Batch counterpart to <see cref="OpenSetUserByteDialogFor"/> for the right-click-on-a-selection flow — pre-fills the dialog from the first selected object's current value (just a starting point when the selection is mixed) and, on confirm, applies the chosen byte to every selected placement via <see cref="MapEditorViewModel.ApplyUserByteToSelection"/>.</summary>
    private void OpenSetUserByteDialogForSelection(MapEditorViewModel vm)
    {
        if (vm.SelectedSprites.Count == 0) return;
        var dialog = new UserByteWindow(vm.SelectedSprites[0].UserByte, vm.TypeOf(vm.SelectedSprites[0])?.Subtypes) { Owner = this };
        if (dialog.ShowDialog() == true) vm.ApplyUserByteToSelection(dialog.Value);
    }

    /// <summary>Shared by the Set Type tool's normal armed-click flow and the right-click one-shot popup — same "doesn't touch IsSetTypeToolActive" reasoning as <see cref="OpenSetUserByteDialogFor"/>.</summary>
    private void OpenSetTypePopupFor(MapEditorViewModel vm, SpritePlacement target)
    {
        _setTypePopupTarget = target;
        vm.BuildSetTypePopupItems(target);
        SetTypePopup.IsOpen = true;
    }

    /// <summary>
    /// Zoom around the cursor: MapCanvasHost's LayoutTransform (not RenderTransform) means e.GetPosition
    /// against any descendant (MapImage, or MapCanvasHost itself) already returns UNSCALED, raw bitmap-pixel
    /// coordinates regardless of the current zoom — exactly the same trick PixelEditorView's fixed 16x zoom
    /// relies on (see its GetPosition(PixelImage) calls, never divided by Zoom). So PaintOrEraseAt's callers
    /// need no changes at all for zoom to work. Re-anchoring the scroll offset here is the only zoom-specific
    /// math needed, to keep the pixel under the cursor fixed on screen across the scale change.
    /// </summary>
    private void MapScrollViewer_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (DataContext is not MapEditorViewModel vm || vm.SelectedMap is null) return;
        e.Handled = true;

        var oldScale = MapZoomTransform.ScaleX;
        var factor = e.Delta > 0 ? ZoomStep : 1 / ZoomStep;
        var newScale = Math.Clamp(oldScale * factor, MinZoom, MaxZoom);
        if (Math.Abs(newScale - oldScale) < 0.0001) return;

        var mouseInContent = e.GetPosition(MapCanvasHost);
        var mouseInViewport = e.GetPosition(MapScrollViewer);

        MapZoomTransform.ScaleX = newScale;
        MapZoomTransform.ScaleY = newScale;
        DrawGrid(); // grid line StrokeThickness is scale-dependent (kept at 1 physical pixel) — must redraw on every zoom change
        DrawSelectionOverlay(); // same 1-physical-pixel StrokeThickness fix applies to the selection rectangle's outline
        MapScrollViewer.UpdateLayout(); // force ScrollViewer's extent to reflect the new scale before re-anchoring the offset below

        MapScrollViewer.ScrollToHorizontalOffset(mouseInContent.X * newScale - mouseInViewport.X);
        MapScrollViewer.ScrollToVerticalOffset(mouseInContent.Y * newScale - mouseInViewport.Y);
    }

    private void MapScrollViewer_OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;

        _isPanning = true;
        _panStartMouse = e.GetPosition(MapScrollViewer);
        _panStartHorizontalOffset = MapScrollViewer.HorizontalOffset;
        _panStartVerticalOffset = MapScrollViewer.VerticalOffset;
        MapScrollViewer.CaptureMouse();
        MapScrollViewer.Cursor = Cursors.SizeAll;
        e.Handled = true;
    }

    private void MapScrollViewer_OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning || e.MiddleButton != MouseButtonState.Pressed) return;

        var delta = e.GetPosition(MapScrollViewer) - _panStartMouse;
        MapScrollViewer.ScrollToHorizontalOffset(_panStartHorizontalOffset - delta.X);
        MapScrollViewer.ScrollToVerticalOffset(_panStartVerticalOffset - delta.Y);
    }

    private void MapScrollViewer_OnPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle) EndPanning();
    }

    private void MapScrollViewer_OnLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isPanning) EndPanning();
    }

    private void EndPanning()
    {
        _isPanning = false;
        MapScrollViewer.ReleaseMouseCapture();
        MapScrollViewer.Cursor = Cursors.Arrow;
    }

    private void EndDrawing()
    {
        _fillPressPixel = null; // capture lost mid fill gesture: drop it, fill nothing
        if (_selectDragMode != SelectDragMode.None)
        {
            MapCanvasHost.ReleaseMouseCapture();
            if (DataContext is MapEditorViewModel selectVm) EndSelectDrag(selectVm);
            return;
        }

        _isDrawing = false;
        _strokeStartCell = null;
        MapCanvasHost.ReleaseMouseCapture();
        if (DataContext is MapEditorViewModel vm) vm.EndStroke();
    }

    /// <summary>
    /// GridSplitter's own built-in resize doesn't reliably re-check downstream columns' MinWidth against
    /// the Grid's CURRENT ActualWidth on every drag tick — none of this window's columns has a MaxWidth,
    /// so growing one past where everything to its right has already bottomed out at its own MinWidth can
    /// commit a width that only becomes valid once the window is resized larger again. This window has
    /// FIVE columns and TWO splitters, so <paramref name="leftCol"/> is neither always the first column
    /// nor is its immediate right neighbor always the last one — <paramref name="reservedLeft"/> is the
    /// CURRENT actual width of everything strictly left of leftCol (fixed for this particular drag, since
    /// only leftCol itself is being resized — read live, not hardcoded, since the OTHER splitter may have
    /// already changed it), and <paramref name="reservedRight"/> is the total MINIMUM width (every
    /// splitter column plus every ColumnDefinition.MinWidth) that must remain available to everything
    /// right of leftCol. Together they give leftCol's true ceiling against the Grid's real current size,
    /// regardless of where leftCol sits in the row. Handling DragDelta ourselves and marking it Handled
    /// replaces GridSplitter's own resize logic entirely.
    /// </summary>
    private void ClampLeftColumnDrag(ColumnDefinition leftCol, double reservedLeft, double reservedRight, double horizontalChange)
    {
        var newWidth = leftCol.ActualWidth + horizontalChange;
        var maxWidth = RootSplitGrid.ActualWidth - reservedLeft - reservedRight;
        leftCol.Width = new GridLength(Math.Clamp(newWidth, leftCol.MinWidth, Math.Max(leftCol.MinWidth, maxWidth)));
    }

    private void MapsSplitter_OnDragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        // LeftPaneColumn is a pass-through spectator for THIS drag — dragging MapsSplitter never touches
        // it, so it stays at its CURRENT ActualWidth, not its MinWidth (only RightPaneColumn, the star
        // column at the far end, actually absorbs MapsColumn's growth).
        var reservedRight = 5 + LeftPaneColumn.ActualWidth + 5 + RightPaneColumn.MinWidth;
        ClampLeftColumnDrag(MapsColumn, reservedLeft: 0, reservedRight, e.HorizontalChange);
        e.Handled = true;
    }

    private void MainSplitter_OnDragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        var reservedLeft = MapsColumn.ActualWidth + 5;
        var reservedRight = 5 + RightPaneColumn.MinWidth;
        ClampLeftColumnDrag(LeftPaneColumn, reservedLeft, reservedRight, e.HorizontalChange);
        e.Handled = true;
    }
}
