using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using ZxNext.App.ViewModels;
using ZxNext.Core.Conversion;
using ZxNext.Core.Model;

namespace ZxNext.App.Views;

public partial class MetatileEditorWindow : Window
{
    /// <summary>Drag format for reordering a metatile within the "Existing metatiles" gallery — carries the dragged MetatileListItemViewModel itself.</summary>
    private const string DragFormat = "ZxNext.MetatileReorder";

    /// <summary>Drag format for dragging a tile straight from the palette onto a draft cell — carries the dragged TilePaletteItemViewModel. Deliberately a different format string from <see cref="DragFormat"/> above so the two drag sources (this window has two separate drag-and-drop features) can never be mistaken for each other.</summary>
    private const string TilePaletteDragFormat = "ZxNext.MetatileTilePaletteDrag";

    private static readonly SolidColorBrush DraftCellDefaultBackground = new(Color.FromRgb(0xEE, 0xEE, 0xEE));
    private static readonly SolidColorBrush DraftCellDropHighlightBackground = new(Color.FromRgb(0xCC, 0xE4, 0xFF));

    /// <summary>Armed in <see cref="MetatileList_OnPreviewMouseLeftButtonDown"/> when the click landed on a draggable item (not the reserved blank) — same "record start position, only actually start DoDragDrop once the mouse clears the OS drag threshold" pattern as SourceImagesPanelView/ProjectTreeView's own drag sources.</summary>
    private Point _dragStart;
    private bool _dragArmed;
    private MetatileListItemViewModel? _dragCandidate;

    /// <summary>The item currently showing a drop-indicator line — at most one at a time, cleared whenever the hovered target changes, the drag leaves the list, or it completes.</summary>
    private MetatileListItemViewModel? _dropIndicatorItem;

    /// <summary>Runs only while a reorder drag from this list is in progress — same "ticks during the blocking DoDragDrop call" approach as ProjectTreeView's own auto-scroll.</summary>
    private DispatcherTimer? _autoScrollTimer;
    private Point _lastDragPosition;

    /// <summary>Same "record start position, only actually start DoDragDrop once past the OS drag threshold" arming as <see cref="_dragStart"/>/<see cref="_dragArmed"/>/<see cref="_dragCandidate"/> above, for dragging a tile out of the palette instead — kept as separate fields since the two drags are otherwise independent (different source list, no reorder/indicator/auto-scroll needed for a palette that's rarely long enough to need it).</summary>
    private Point _tileDragStart;
    private bool _tileDragArmed;
    private TilePaletteItemViewModel? _tileDragCandidate;

    public MetatileEditorWindow()
    {
        InitializeComponent();
    }

    /// <summary>Ends any armed-but-not-started drag (either list) on button release, so a plain click that didn't turn into a drag never leaves an arm flag set for a later mouse-move to act on.</summary>
    private void Window_OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _dragArmed = false;
        _dragCandidate = null;
        _tileDragArmed = false;
        _tileDragCandidate = null;
    }

    /// <summary>
    /// GridSplitter's own built-in resize doesn't reliably re-check the star-width RightPaneColumn's
    /// MinWidth against the Grid's CURRENT ActualWidth on every drag tick — neither column has a
    /// MaxWidth, so a fast drag can grow LeftPaneColumn past where RightPaneColumn bottoms out at its
    /// own MinWidth, committing a width that only becomes valid once the window is resized larger again.
    /// Handling DragDelta ourselves and marking it Handled replaces GridSplitter's own resize logic
    /// entirely: every drag tick grows/shrinks LeftPaneColumn by how much slack RightPaneColumn
    /// currently has above its own MinWidth (computed fresh from ActualWidth each tick), so it can never
    /// push either column out of range even transiently.
    /// </summary>
    private void MainSplitter_OnDragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        var newWidth = LeftPaneColumn.ActualWidth + e.HorizontalChange;
        var maxWidth = LeftPaneColumn.ActualWidth + (RightPaneColumn.ActualWidth - RightPaneColumn.MinWidth);
        LeftPaneColumn.Width = new GridLength(Math.Clamp(newWidth, LeftPaneColumn.MinWidth, Math.Max(LeftPaneColumn.MinWidth, maxWidth)));
        e.Handled = true;
    }

    /// <summary>
    /// Ctrl/Shift+click builds a multi-selection using the ListBox's own native SelectionMode="Extended"
    /// handling (nothing to do here for that — it just works once that's set) — this only needs to make
    /// sure a Ctrl/Shift-click never ALSO arms a reorder drag: without the modifier check below, a slightly
    /// jittery Ctrl-click could cross the OS drag-distance threshold before mouse-up and start reordering
    /// instead of just toggling that item's selection.
    /// </summary>
    private void MetatileList_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Disarm any drag left armed by a PREVIOUS click before the early returns below — a click on the
        // list's scrollbar, on empty space, or a Ctrl/Shift-click otherwise leaves _dragArmed set from the
        // last real item click, and the next mouse-move-with-button-down then fires a phantom reorder of
        // that stale candidate (eating the click that triggered it). Re-armed only if this lands on an item.
        _dragArmed = false;
        _dragCandidate = null;

        var originalSource = e.OriginalSource as DependencyObject;
        if (FindAncestorDataContext<MetatileListItemViewModel>(originalSource) is not { } item) return;
        if (Keyboard.Modifiers != ModifierKeys.None) return; // Ctrl/Shift-click: let native multi-select handle it, never a drag source

        _dragStart = e.GetPosition(null);
        _dragCandidate = item;
        _dragArmed = !item.IsReservedBlank; // the reserved blank must always stay first — never a valid drag source
    }

    /// <summary>Marks the tiles of all selected metatiles in the palette. Never scrolls it: the user keeps their place.</summary>
    private void MetatileList_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not MetatileEditorViewModel vm) return;
        vm.MarkTilesOf(MetatileList.SelectedItems.Cast<MetatileListItemViewModel>().Select(i => i.Metatile));
    }

    /// <summary>Reads whatever's currently selected in the "Existing metatiles" ListBox (native multi-select — Ctrl/Shift+click) and hands the underlying Metatiles to the ViewModel. Not a bound Command: ListBox.SelectedItems isn't a bindable dependency property, so the View has to read it directly.</summary>
    private void DeleteSelectedMetatiles_OnClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MetatileEditorViewModel vm) return;
        var selected = MetatileList.SelectedItems.Cast<MetatileListItemViewModel>().Select(i => i.Metatile).ToList();
        vm.DeleteMetatiles(selected);
    }

    /// <summary>
    /// Right-click "Rename..." on a gallery item. Reads the metatile straight off the clicked item's own
    /// DataContext (a ContextMenu lives outside the ListBox's visual tree, so the usual visual-tree walk
    /// would find nothing) — deliberately independent of the ListBox selection, which has a different job
    /// here (selecting a metatile loads it into the draft for editing).
    /// </summary>
    private void RenameMetatileMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: MetatileListItemViewModel item }) RenameMetatile(item);
    }

    /// <summary>Hands the metatile up to whoever owns the project's assets and source images (MainWindow): replacing a picture imports tiles and touches the project tree, neither of which this dialog owns.</summary>
    private void ReplaceImageMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MetatileEditorViewModel vm) return;
        if (sender is MenuItem { DataContext: MetatileListItemViewModel { IsReservedBlank: false } item }) vm.RequestReplaceImage(item.Metatile);
    }

    /// <summary>Offers the selected metatiles, or the whole list when the clicked one is not part of a multi-selection. Starts on the clicked one.</summary>
    private void ReplaceImagesMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MetatileEditorViewModel vm) return;
        if (sender is not MenuItem { DataContext: MetatileListItemViewModel { IsReservedBlank: false } item }) return;

        var selected = MetatileList.SelectedItems.Cast<MetatileListItemViewModel>().ToHashSet();
        var offered = selected.Count > 1 && selected.Contains(item) ? vm.Metatiles.Where(selected.Contains) : vm.Metatiles;
        vm.RequestReplaceImages(offered.Where(i => !i.IsReservedBlank).Select(i => i.Metatile).ToList(), item.Metatile);
    }

    private void CopyMetatileMenuItem_OnClick(object sender, RoutedEventArgs e) => ApplyToClicked(sender, (vm, metatiles) => vm.CopyMetatiles(metatiles));

    /// <summary>Rotate and mirror items; the Tag says which.</summary>
    private void TurnMetatileMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: PictureTurn turn }) ApplyToClicked(sender, (vm, metatiles) => vm.TurnMetatiles(metatiles, turn));
    }

    /// <summary>In: the clicked menu item. Runs the action on its metatile, or on the whole selection when it is part of one, and selects the result.</summary>
    private void ApplyToClicked(object sender, Func<MetatileEditorViewModel, IReadOnlyList<Metatile>, List<MetatileListItemViewModel>> action)
    {
        if (DataContext is not MetatileEditorViewModel vm) return;
        if (sender is not MenuItem { DataContext: MetatileListItemViewModel { CanCopyAndTurn: true } item }) return;

        var selected = MetatileList.SelectedItems.Cast<MetatileListItemViewModel>().ToHashSet();
        var targets = selected.Contains(item) ? vm.Metatiles.Where(m => selected.Contains(m) && m.CanCopyAndTurn).ToList() : [item];
        var results = action(vm, targets.Select(i => i.Metatile).ToList());
        if (results.Count == 0) return;

        MetatileList.SelectedItems.Clear();
        foreach (var result in results.Where(MetatileList.Items.Contains)) MetatileList.SelectedItems.Add(result);
    }

    /// <summary>F2 on the gallery renames whatever single item is selected — the keyboard twin of the right-click menu item above. Ignored for a multi-selection (renaming several metatiles to one name is impossible, names are unique ASM labels).</summary>
    private void MetatileList_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Shortcuts.RenameKey) return;
        if (MetatileList.SelectedItems.Count != 1 || MetatileList.SelectedItem is not MetatileListItemViewModel item) return;

        e.Handled = true;
        RenameMetatile(item);
    }

    /// <summary>Shared by the right-click menu item and F2 — reuses the same rename dialog the Project Tree's own tile/sprite rename uses, with the uniqueness check the ViewModel owns (metatile names, plus the underlying tile's on a 1x1 project).</summary>
    private void RenameMetatile(MetatileListItemViewModel item)
    {
        if (DataContext is not MetatileEditorViewModel vm) return;
        if (item.IsReservedBlank) return; // the context menu item is already disabled for it; F2 needs its own guard

        var dialog = new RenameAssetWindow(item.Name, candidate => vm.IsRenameNameTaken(item.Metatile, candidate),
            "Another metatile (or, on a 1x1 project, another tile) already uses this name.")
        {
            Owner = this,
            Title = "Rename metatile"
        };
        if (dialog.ShowDialog() == true) vm.RenameMetatile(item.Metatile, dialog.NewName);
    }

    /// <summary>Fires continuously while a mouse button is held over the list — only actually starts a drag once armed and past the OS's drag distance threshold, same pattern as ProjectTreeView's own drag source.</summary>
    private void MetatileList_OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragArmed || e.LeftButton != MouseButtonState.Pressed || _dragCandidate is not { } dragged) return;

        var current = e.GetPosition(null);
        if (Math.Abs(current.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _dragArmed = false;
        StartAutoScroll();
        try
        {
            DragDrop.DoDragDrop(MetatileList, new DataObject(DragFormat, dragged), DragDropEffects.Move);
        }
        finally
        {
            StopAutoScroll();
            ClearDropIndicator();
        }
    }

    private void StartAutoScroll()
    {
        _autoScrollTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(40) };
        _autoScrollTimer.Tick += AutoScrollTimer_OnTick;
        _autoScrollTimer.Start();
    }

    private void StopAutoScroll()
    {
        if (_autoScrollTimer is null) return;
        _autoScrollTimer.Stop();
        _autoScrollTimer.Tick -= AutoScrollTimer_OnTick;
        _autoScrollTimer = null;
    }

    /// <summary>Scrolls the gallery a little whenever the last-known drag position (updated in <see cref="MetatileList_OnDragOver"/>) sits within a small band of the list's own top/bottom edge — the gallery still scrolls vertically (rows wrap horizontally, but the whole thing scrolls up/down), so this is the same axis ProjectTreeView's auto-scroll uses.</summary>
    private void AutoScrollTimer_OnTick(object? sender, EventArgs e)
    {
        if (FindVisualChild<ScrollViewer>(MetatileList) is not { } scrollViewer) return;
        const double edge = 28;
        const double step = 14;
        if (_lastDragPosition.Y < edge) scrollViewer.ScrollToVerticalOffset(Math.Max(0, scrollViewer.VerticalOffset - step));
        else if (_lastDragPosition.Y > MetatileList.ActualHeight - edge) scrollViewer.ScrollToVerticalOffset(scrollViewer.VerticalOffset + step);
    }

    private void ClearDropIndicator()
    {
        if (_dropIndicatorItem is null) return;
        _dropIndicatorItem.ShowDropIndicatorLeft = false;
        _dropIndicatorItem.ShowDropIndicatorRight = false;
        _dropIndicatorItem = null;
    }

    /// <summary>Which half of the hovered item's container the pointer is over — the gallery flows left-to-right (WrapPanel), so this is horizontal, unlike the main tree's vertical top/bottom split. Shared by DragOver (live indicator/cursor feedback) and Drop (the actual decision), so they can never disagree.</summary>
    private static bool IsInsertAfter(DependencyObject? originalSource, DragEventArgs e)
    {
        if (FindAncestor<ListBoxItem>(originalSource) is { ActualWidth: > 0 } container)
        {
            return e.GetPosition(container).X > container.ActualWidth / 2;
        }
        return true;
    }

    private static bool CanReorder(MetatileListItemViewModel dragged, MetatileListItemViewModel? target) =>
        target is not null && target != dragged && target.Metatile.GridSize == dragged.Metatile.GridSize;

    private void MetatileList_OnDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DragFormat) || e.Data.GetData(DragFormat) is not MetatileListItemViewModel dragged)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        _lastDragPosition = e.GetPosition(MetatileList);
        var originalSource = e.OriginalSource as DependencyObject;
        var target = FindAncestorDataContext<MetatileListItemViewModel>(originalSource);

        var insertAfter = IsInsertAfter(originalSource, e);
        var valid = CanReorder(dragged, target) && !(target!.IsReservedBlank && !insertAfter);
        if (valid)
        {
            if (!ReferenceEquals(_dropIndicatorItem, target))
            {
                ClearDropIndicator();
                _dropIndicatorItem = target;
            }
            target!.ShowDropIndicatorLeft = !insertAfter;
            target.ShowDropIndicatorRight = insertAfter;
        }
        else
        {
            ClearDropIndicator();
        }

        e.Effects = valid ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void MetatileList_OnDragLeave(object sender, DragEventArgs e) => ClearDropIndicator();

    private void MetatileList_OnDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DragFormat) || e.Data.GetData(DragFormat) is not MetatileListItemViewModel dragged) return;
        if (DataContext is not MetatileEditorViewModel vm) return;

        var originalSource = e.OriginalSource as DependencyObject;
        var target = FindAncestorDataContext<MetatileListItemViewModel>(originalSource);
        ClearDropIndicator();
        if (!CanReorder(dragged, target)) return;

        var insertAfter = IsInsertAfter(originalSource, e);
        if (target!.IsReservedBlank && !insertAfter) return; // never allowed to bump it out of the first slot

        vm.ReorderMetatile(dragged.Metatile.Id, target.Metatile.Id, insertAfter);
    }

    /// <summary>Drag source: dragging a tile out of the palette — same arm-on-down/start-past-threshold pattern as <see cref="MetatileList_OnPreviewMouseLeftButtonDown"/>/<see cref="MetatileList_OnPreviewMouseMove"/> above, just without any reorder/indicator/auto-scroll machinery (nothing here reorders the palette itself). Doesn't suppress the ListBox's own click-to-select — a drag naturally starts from an item MouseDown already selected on its way through, exactly like the existing reorder drag coexists with MetatileList's own selection.</summary>
    private void TilePaletteList_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _tileDragArmed = false; // see MetatileList_OnPreviewMouseLeftButtonDown — disarm a stale candidate before the early return
        _tileDragCandidate = null;

        var originalSource = e.OriginalSource as DependencyObject;
        if (FindAncestorDataContext<TilePaletteItemViewModel>(originalSource) is not { } item) return;

        _tileDragStart = e.GetPosition(null);
        _tileDragCandidate = item;
        _tileDragArmed = true;
    }

    private void TilePaletteList_OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_tileDragArmed || e.LeftButton != MouseButtonState.Pressed || _tileDragCandidate is not { } dragged) return;

        var current = e.GetPosition(null);
        if (Math.Abs(current.X - _tileDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _tileDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _tileDragArmed = false;
        DragDrop.DoDragDrop(TilePaletteList, new DataObject(TilePaletteDragFormat, dragged), DragDropEffects.Copy);
    }

    /// <summary>Drop target: one draft cell's paint Button (see the DataTemplate in MetatileEditorWindow.xaml) — DataContext is the MetatileCellViewModel itself, same as the Button's existing Command/CommandParameter binding, so no ancestor lookup is needed here unlike the reorder feature's list-item search.</summary>
    private void DraftCell_OnDragOver(object sender, DragEventArgs e)
    {
        var valid = e.Data.GetDataPresent(TilePaletteDragFormat);
        e.Effects = valid ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;

        if (sender is Button button) button.Background = valid ? DraftCellDropHighlightBackground : DraftCellDefaultBackground;
    }

    private void DraftCell_OnDragLeave(object sender, DragEventArgs e)
    {
        if (sender is Button button) button.Background = DraftCellDefaultBackground;
    }

    private void DraftCell_OnDrop(object sender, DragEventArgs e)
    {
        if (sender is Button button) button.Background = DraftCellDefaultBackground;
        if (!e.Data.GetDataPresent(TilePaletteDragFormat) || e.Data.GetData(TilePaletteDragFormat) is not TilePaletteItemViewModel dragged) return;
        if (sender is not Button { DataContext: MetatileCellViewModel cell }) return;
        if (DataContext is not MetatileEditorViewModel vm) return;

        vm.AssignTileToCell(cell, dragged.Asset);
    }

    /// <summary>See ProjectTreeView's own copy of this same helper for why non-Visual OriginalSource nodes (e.g. a Run inside rendered text) need the LogicalTreeHelper fallback.</summary>
    private static T? FindAncestorDataContext<T>(DependencyObject? source) where T : class
    {
        while (source is not null)
        {
            if (source is FrameworkElement { DataContext: T match }) return match;
            source = source is Visual or Visual3D ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return null;
    }

    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match) return match;
            source = source is Visual or Visual3D ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return null;
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) return match;
            if (FindVisualChild<T>(child) is { } nested) return nested;
        }
        return null;
    }
}
