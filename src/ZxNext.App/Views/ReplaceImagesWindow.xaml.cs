using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ZxNext.App.ViewModels;
using ZxNext.Core.AtlasSlicer;

namespace ZxNext.App.Views;

/// <summary>Pairs metatiles (left) with cells of a source image (right). See <see cref="ReplaceImagesViewModel"/>.</summary>
public partial class ReplaceImagesWindow : Window
{
    private static readonly double[] ZoomSteps = [0.125, 0.25, 0.5, 1, 2, 3, 4, 6, 8, 12, 16, 24, 32];

    private ReplaceImagesViewModel Vm => (ReplaceImagesViewModel)DataContext;

    /// <summary>The cost line is worked out a moment after the last change, so quick clicks stay quick.</summary>
    private readonly DispatcherTimer _planTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    /// <summary>Zoom picked with the wheel; null = fit the whole picture, following the window size.</summary>
    private double? _zoomChoice;
    private double _scale = 1;
    private SourceImageViewModel? _shownSource;

    private bool _panning;
    private Point _panStart;
    private double _panStartHorizontal;
    private double _panStartVertical;

    /// <summary>Cell under the pointer (-1 = none), and the one a drag started on (null = no drag).</summary>
    private int _pointedCell = -1;
    private int? _dragStartCell;

    public ReplaceImagesWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            Vm.SheetChanged += OnSheetChanged;
            ShowSource();
        };
        Loaded += (_, _) =>
        {
            if (_firstPair is null) SelectNextFree(null);
            else
            {
                PairList.SelectedItem = _firstPair;
                PairList.ScrollIntoView(_firstPair);
            }
            PairList.Focus();
        };
        _planTimer.Tick += (_, _) => { _planTimer.Stop(); Vm.UpdatePlan(); };
        Closed += (_, _) => _planTimer.Stop();

        // Typing a filter moves the highlight to a metatile that is really shown, or the next click would go to a hidden one.
        var filterText = DependencyPropertyDescriptor.FromProperty(FilterBox.TextProperty, typeof(FilterBox));
        filterText.AddValueChanged(NameFilter, OnFilterChanged);
        Closed += (_, _) => filterText.RemoveValueChanged(NameFilter, OnFilterChanged);
    }

    private MetatilePairViewModel? _firstPair;

    /// <summary>In: the metatile to highlight when the window opens.</summary>
    public void SelectPair(MetatilePairViewModel pair) => _firstPair = pair;

    // ---- the list

    private void OnFilterChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        var text = NameFilter.Text.Trim();
        if (text.Length == 0 || PairList.SelectedItems.Cast<object>().All(i => ListFilter.Matches(i, text)) && PairList.SelectedItem is not null) return;
        SelectNextFree(null);
        CollectionViewSource.GetDefaultView(PairList.ItemsSource).Refresh(); // drops the old selection, which the filter always keeps
    });

    /// <summary>Metatiles shown in the list now, in its order.</summary>
    private List<MetatilePairViewModel> VisiblePairs()
    {
        var text = NameFilter.Text.Trim();
        return PairList.Items.Cast<MetatilePairViewModel>().Where(p => text.Length == 0 || ListFilter.Matches(p, text)).ToList();
    }

    /// <summary>Highlights the next metatile without a new picture, after the given one, then from the top. None left: nothing highlighted.</summary>
    private void SelectNextFree(MetatilePairViewModel? after)
    {
        var visible = VisiblePairs();
        var start = after is null ? 0 : visible.IndexOf(after) + 1;
        var next = visible.Skip(start).Concat(visible.Take(start)).FirstOrDefault(p => !p.IsAssigned);
        PairList.SelectedItems.Clear();
        PairList.SelectedItem = next;
        if (next is not null) PairList.ScrollIntoView(next);
    }

    private List<MetatilePairViewModel> SelectedPairs()
    {
        var selected = PairList.SelectedItems.Cast<MetatilePairViewModel>().ToHashSet();
        return Vm.Pairs.Where(selected.Contains).ToList();
    }

    private void PairList_OnSelectionChanged(object sender, SelectionChangedEventArgs e) => DrawCurrent();

    private void ClearSelected_OnClick(object sender, RoutedEventArgs e) => ClearSelected();

    private void ClearSelected() => Vm.Assign(SelectedPairs().Where(p => p.IsAssigned).Select(p => (p, (PixelRect?)null)).ToList());

    private void Undo_OnClick(object sender, RoutedEventArgs e) => Undo();

    private void Undo()
    {
        if (Vm.Undo() is not [var first, ..]) return;
        PairList.SelectedItems.Clear();
        PairList.SelectedItem = first;
        PairList.ScrollIntoView(first);
    }

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox) return;
        if (e.Key == Key.Delete) ClearSelected();
        else if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control) Undo();
        else return;
        e.Handled = true;
    }

    // ---- pairing

    /// <summary>One cell clicked: every selected metatile gets it.</summary>
    private void AssignCell(PixelRect cell)
    {
        var targets = SelectedPairs();
        if (targets.Count == 0)
        {
            Vm.HoverText = "Nothing is highlighted: pick a metatile in the list first.";
            return;
        }
        Vm.Assign(targets.Select(t => (t, (PixelRect?)cell)).ToList());
        SelectNextFree(targets[^1]);
    }

    /// <summary>
    /// Several cells dragged over: they go one by one to the selected metatiles, or, with one selected,
    /// to it and the metatiles after it that have no new picture yet. Empty cells are skipped.
    /// </summary>
    private void AssignCells(List<PixelRect> cells)
    {
        cells = cells.Where(c => !Vm.IsEmpty(c)).ToList();
        var targets = SelectedPairs();
        if (targets.Count == 0 || cells.Count == 0) return;
        if (targets.Count == 1)
        {
            var visible = VisiblePairs();
            targets.AddRange(visible.Skip(visible.IndexOf(targets[0]) + 1).Where(p => !p.IsAssigned));
        }

        var count = Math.Min(cells.Count, targets.Count);
        Vm.Assign(Enumerable.Range(0, count).Select(i => (targets[i], (PixelRect?)cells[i])).ToList());
        SelectNextFree(targets[count - 1]);
    }

    /// <summary>Cells of the rectangle between two cells, row by row.</summary>
    private static List<PixelRect> CellsBetween(IReadOnlyList<PixelRect> cells, int a, int b)
    {
        if (a >= cells.Count || b >= cells.Count) return [];
        var left = Math.Min(cells[a].X, cells[b].X);
        var right = Math.Max(cells[a].X, cells[b].X);
        var top = Math.Min(cells[a].Y, cells[b].Y);
        var bottom = Math.Max(cells[a].Y, cells[b].Y);
        return cells.Where(c => c.X >= left && c.X <= right && c.Y >= top && c.Y <= bottom).ToList();
    }

    private void SheetHost_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var pos = e.GetPosition(SheetHost);
        var cell = Vm.CellAt(pos.X, pos.Y);
        if (cell < 0 || !SheetHost.CaptureMouse()) return;
        _dragStartCell = _pointedCell = cell;
        DrawPointed();
        e.Handled = true;
    }

    private void SheetHost_OnMouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(SheetHost);
        var cell = Vm.CellAt(pos.X, pos.Y);
        if (cell < 0 && _dragStartCell is not null) return; // between cells or outside: the last one stays
        if (cell == _pointedCell) return;
        _pointedCell = cell;
        DrawPointed();
    }

    private void SheetHost_OnMouseLeave(object sender, MouseEventArgs e)
    {
        if (_dragStartCell is not null) return;
        _pointedCell = -1;
        DrawPointed();
    }

    private void SheetHost_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragStartCell is not { } start) return;
        var end = _pointedCell;
        SheetHost.ReleaseMouseCapture(); // clears the drag
        e.Handled = true;

        var cells = Vm.Cells();
        if (start == end) AssignCell(cells[start]);
        else AssignCells(CellsBetween(cells, start, end));
    }

    private void SheetHost_OnLostMouseCapture(object sender, MouseEventArgs e)
    {
        _dragStartCell = null;
        DrawPointed();
    }

    // ---- drawing

    private void OnSheetChanged()
    {
        if (Vm.SelectedSource != _shownSource) ShowSource();
        else DrawSheet();
        _planTimer.Stop();
        _planTimer.Start();
    }

    private void ShowSource()
    {
        _shownSource = Vm.SelectedSource;
        _pointedCell = -1;
        _zoomChoice = null;
        SheetHost.Width = _shownSource?.Width ?? 0;
        SheetHost.Height = _shownSource?.Height ?? 0;
        ApplyZoom();
    }

    private void DrawSheet()
    {
        var cells = Vm.Cells();
        if (_pointedCell >= cells.Count) _pointedCell = -1;
        Draw(GridCells, cells, 1);
        Draw(UsedCells, SpotsOf(Vm.Pairs), 2);
        DrawCurrent();
        DrawPointed();
    }

    private void DrawCurrent() => Draw(CurrentCells, SpotsOf(SelectedPairs()), 3);

    private void DrawPointed()
    {
        var cells = Vm.Cells();
        var pointed = _pointedCell < 0 || _pointedCell >= cells.Count ? [] : CellsBetween(cells, _dragStartCell ?? _pointedCell, _pointedCell);
        Draw(PointedCells, pointed, 2);

        var users = pointed.Count == 1 ? string.Join(", ", Vm.PairsAt(pointed[0]).Select(p => p.Name)) : "";
        Vm.HoverText = pointed.Count switch
        {
            0 => "",
            1 => $"Cell at {pointed[0].X},{pointed[0].Y}{(users.Length > 0 ? $": {users}" : "")}",
            _ => $"{pointed.Count} cells"
        };
    }

    /// <summary>Places on the shown sheet these metatiles take their pictures from.</summary>
    private List<PixelRect> SpotsOf(IEnumerable<MetatilePairViewModel> pairs) => pairs
        .Select(p => p.Spot)
        .Where(s => s is not null && s.Source == Vm.SelectedSource)
        .Select(s => new PixelRect(s!.X, s.Y, Vm.CellSize, Vm.CellSize))
        .Distinct()
        .ToList();

    /// <summary>In: a shape, the cells it outlines, the line width in screen pixels. Lines are drawn inside each cell.</summary>
    private void Draw(System.Windows.Shapes.Path shape, IReadOnlyList<PixelRect> cells, double width)
    {
        var thickness = Math.Min(width / _scale, Vm.CellSize / 4.0);
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            foreach (var cell in cells)
            {
                var left = cell.X + thickness / 2;
                var top = cell.Y + thickness / 2;
                var right = cell.X + cell.Width - thickness / 2;
                var bottom = cell.Y + cell.Height - thickness / 2;
                context.BeginFigure(new Point(left, top), isFilled: true, isClosed: true);
                context.PolyLineTo([new Point(right, top), new Point(right, bottom), new Point(left, bottom)], isStroked: true, isSmoothJoin: false);
            }
        }
        geometry.Freeze();
        shape.StrokeThickness = thickness;
        shape.Data = geometry;
    }

    // ---- zoom and pan

    private void ApplyZoom()
    {
        if (DataContext is not ReplaceImagesViewModel vm) return;
        _scale = _zoomChoice ?? FitScale(vm.SelectedSource);
        SheetHost.LayoutTransform = new ScaleTransform(_scale, _scale);
        ZoomLabel.Text = $"{_scale * 100:0}%";
        DrawSheet();
    }

    /// <summary>Biggest zoom that shows the whole picture; a whole number above 1x.</summary>
    private double FitScale(SourceImageViewModel? source)
    {
        if (source is null) return 1;
        var fit = Math.Min(Math.Max(1, SheetScroll.ActualWidth - 6) / source.Width, Math.Max(1, SheetScroll.ActualHeight - 6) / source.Height);
        return Math.Clamp(fit >= 1 ? Math.Floor(fit) : fit, 0.05, ZoomSteps[^1]);
    }

    private void Fit_OnClick(object sender, RoutedEventArgs e)
    {
        _zoomChoice = null;
        ApplyZoom();
    }

    private void SheetScroll_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_zoomChoice is null) ApplyZoom();
    }

    /// <summary>One zoom step, keeping the picture point under the cursor in place.</summary>
    private void SheetScroll_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        if (_panning || _dragStartCell is not null || Vm.SelectedSource is null) return;

        var next = e.Delta > 0
            ? ZoomSteps.FirstOrDefault(z => z > _scale * 1.001)
            : ZoomSteps.LastOrDefault(z => z < _scale * 0.999);
        if (next == 0) return; // already at the end of the steps

        var inImage = e.GetPosition(SheetHost);
        var inViewport = e.GetPosition(SheetScroll);
        _zoomChoice = next;
        ApplyZoom();

        SheetScroll.UpdateLayout(); // the new scroll range exists only after layout
        SheetScroll.ScrollToHorizontalOffset(inImage.X * _scale - inViewport.X);
        SheetScroll.ScrollToVerticalOffset(inImage.Y * _scale - inViewport.Y);
    }

    private void SheetScroll_OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || _dragStartCell is not null) return;
        _panStart = e.GetPosition(SheetScroll);
        _panStartHorizontal = SheetScroll.HorizontalOffset;
        _panStartVertical = SheetScroll.VerticalOffset;
        _panning = SheetScroll.CaptureMouse();
        e.Handled = true;
    }

    private void SheetScroll_OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_panning) return;
        var pos = e.GetPosition(SheetScroll);
        SheetScroll.ScrollToHorizontalOffset(_panStartHorizontal - (pos.X - _panStart.X));
        SheetScroll.ScrollToVerticalOffset(_panStartVertical - (pos.Y - _panStart.Y));
    }

    private void SheetScroll_OnPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || !_panning) return;
        SheetScroll.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void SheetScroll_OnLostMouseCapture(object sender, MouseEventArgs e) => _panning = false;

    /// <summary>Own resize: GridSplitter alone can push the right side below its minimum width.</summary>
    private void Splitter_OnDragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        var max = LeftPaneColumn.ActualWidth + (RightPaneColumn.ActualWidth - RightPaneColumn.MinWidth);
        LeftPaneColumn.Width = new GridLength(Math.Clamp(LeftPaneColumn.ActualWidth + e.HorizontalChange, LeftPaneColumn.MinWidth, Math.Max(LeftPaneColumn.MinWidth, max)));
        e.Handled = true;
    }

    // ---- closing

    private void Replace_OnClick(object sender, RoutedEventArgs e)
    {
        _planTimer.Stop();
        if (!Vm.UpdatePlan())
        {
            MessageBox.Show(this, Vm.PlanText, "Replace images", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var text = $"{Vm.PlanText}\n\nMetatiles keep their names and indices, so maps stay as they are. Tile indices can change.\n\nThis cannot be undone. Replace?";
        if (MessageBox.Show(this, text, "Replace images", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes) DialogResult = true;
    }

    private void Window_OnClosing(object? sender, CancelEventArgs e)
    {
        if (DialogResult == true || !Vm.HasPairs) return;
        e.Cancel = MessageBox.Show(this, $"Close and lose {Vm.AssignedCount} pair(s)?", "Replace images", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes;
    }
}
