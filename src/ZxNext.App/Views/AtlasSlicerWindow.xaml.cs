using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ZxNext.App.ViewModels;
using ZxNext.Core.AtlasSlicer;

namespace ZxNext.App.Views;

public partial class AtlasSlicerWindow : Window
{
    private static readonly double[] ZoomSteps = [0.125, 0.25, 0.5, 1, 2, 3, 4, 6, 8, 12, 16, 24, 32];

    private AtlasSlicerViewModel Vm => (AtlasSlicerViewModel)DataContext;

    /// <summary>Zoom picked with the wheel; null = fit the whole picture, following the window size.</summary>
    private double? _zoomChoice;
    private double _scale = 1;

    private bool _panning;
    private Point _panStart;
    private double _panStartHorizontal;
    private double _panStartVertical;

    /// <summary>Last pointer position of the select/deselect drag, in source pixels; null = no drag.</summary>
    private Point? _strokeLast;

    public AtlasSlicerWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Setup();
    }

    private void Setup()
    {
        PreviewHost.Width = Vm.SourceWidth;
        PreviewHost.Height = Vm.SourceHeight;

        Vm.PropertyChanged += Vm_OnPropertyChanged;
        ApplyZoom();
    }

    /// <summary>Every grid or selection change ends in a new <see cref="AtlasSlicerViewModel.IncludedUnits"/> list.</summary>
    private void Vm_OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AtlasSlicerViewModel.IncludedUnits)) DrawGrid();
    }

    private void ApplyZoom()
    {
        if (DataContext is not AtlasSlicerViewModel vm) return;

        _scale = _zoomChoice ?? FitScale(vm);
        PreviewHost.LayoutTransform = new ScaleTransform(_scale, _scale);
        ZoomLabel.Text = $"{_scale * 100:0}%";
        DrawGrid();
    }

    /// <summary>Biggest zoom that shows the whole picture; a whole number above 1x.</summary>
    private double FitScale(AtlasSlicerViewModel vm)
    {
        var fit = Math.Min(Math.Max(1, PreviewScroll.ActualWidth - 6) / vm.SourceWidth,
            Math.Max(1, PreviewScroll.ActualHeight - 6) / vm.SourceHeight);
        return Math.Clamp(fit >= 1 ? Math.Floor(fit) : fit, 0.05, ZoomSteps[^1]);
    }

    /// <summary>Green = included, red with a wash = excluded. Outlines stay one screen pixel wide at any zoom.</summary>
    private void DrawGrid()
    {
        var rects = Vm.ComputeCellRects();
        var included = Vm.IncludedUnits;
        var thickness = Math.Min(1 / _scale, Math.Min(Vm.CellWidth, Vm.CellHeight) / 4.0);

        IncludedCells.StrokeThickness = ExcludedCells.StrokeThickness = thickness;
        IncludedCells.Data = CellsGeometry(rects, i => i >= included.Count || included[i], thickness);
        ExcludedCells.Data = CellsGeometry(rects, i => i < included.Count && !included[i], thickness);
    }

    /// <summary>In: cells and which of them to take. Out: one geometry with their outlines, drawn inside each cell.</summary>
    private static Geometry CellsGeometry(IReadOnlyList<PixelRect> rects, Func<int, bool> take, double thickness)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            for (var i = 0; i < rects.Count; i++)
            {
                if (!take(i)) continue;
                var left = rects[i].X + thickness / 2;
                var top = rects[i].Y + thickness / 2;
                var right = rects[i].X + rects[i].Width - thickness / 2;
                var bottom = rects[i].Y + rects[i].Height - thickness / 2;
                context.BeginFigure(new Point(left, top), isFilled: true, isClosed: true);
                context.PolyLineTo([new Point(right, top), new Point(right, bottom), new Point(left, bottom)], isStroked: true, isSmoothJoin: false);
            }
        }
        geometry.Freeze();
        return geometry;
    }

    /// <summary>Starts a stroke: the cell under the pointer flips, and dragging gives the same state to every cell passed over.</summary>
    private void PreviewHost_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!PreviewHost.CaptureMouse()) return;

        Vm.BeginStroke();
        _strokeLast = StrokePosition(e);
        PaintTo(_strokeLast.Value);
        e.Handled = true;
    }

    private void PreviewHost_OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_strokeLast is not null) PaintTo(StrokePosition(e));
    }

    private void PreviewHost_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_strokeLast is null) return;
        PreviewHost.ReleaseMouseCapture(); // ends the stroke, see below
        e.Handled = true;
    }

    private void PreviewHost_OnLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_strokeLast is null) return;
        _strokeLast = null;
        Vm.EndStroke();
    }

    /// <summary>Out: pointer in source pixels, held inside the visible area so cells scrolled out of sight are never painted.</summary>
    private Point StrokePosition(MouseEventArgs e)
    {
        var pos = e.GetPosition(PreviewScroll);
        var visible = new Point(
            Math.Clamp(pos.X, 0, Math.Max(0, PreviewScroll.ViewportWidth - 1)),
            Math.Clamp(pos.Y, 0, Math.Max(0, PreviewScroll.ViewportHeight - 1)));
        return PreviewScroll.TranslatePoint(visible, PreviewHost);
    }

    /// <summary>Paints every cell between the last position and this one: a fast drag skips over cells between two mouse events.</summary>
    private void PaintTo(Point to)
    {
        var from = _strokeLast ?? to;
        _strokeLast = to;

        var grid = Vm.BuildParameters();
        var steps = Math.Max(1, (int)Math.Ceiling(Math.Max(Math.Abs(to.X - from.X), Math.Abs(to.Y - from.Y))));
        Vm.PaintUnits(Enumerable.Range(0, steps + 1)
            .Select(i => from + (to - from) * ((double)i / steps))
            .Select(p => grid.IndexOfCellAt(p.X, p.Y, Vm.SourceWidth, Vm.SourceHeight)));
    }

    private void Fit_OnClick(object sender, RoutedEventArgs e)
    {
        _zoomChoice = null;
        ApplyZoom();
    }

    private void PreviewScroll_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_zoomChoice is null) ApplyZoom();
    }

    /// <summary>One zoom step, keeping the picture point under the cursor in place.</summary>
    private void PreviewScroll_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        if (_panning || _strokeLast is not null) return;

        var next = e.Delta > 0
            ? ZoomSteps.FirstOrDefault(z => z > _scale * 1.001)
            : ZoomSteps.LastOrDefault(z => z < _scale * 0.999);
        if (next == 0) return; // already at the end of the steps

        var inImage = e.GetPosition(PreviewHost);
        var inViewport = e.GetPosition(PreviewScroll);
        _zoomChoice = next;
        ApplyZoom();

        PreviewScroll.UpdateLayout(); // the new scroll range exists only after layout
        PreviewScroll.ScrollToHorizontalOffset(inImage.X * _scale - inViewport.X);
        PreviewScroll.ScrollToVerticalOffset(inImage.Y * _scale - inViewport.Y);
    }

    private void PreviewScroll_OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || _strokeLast is not null) return;

        _panStart = e.GetPosition(PreviewScroll);
        _panStartHorizontal = PreviewScroll.HorizontalOffset;
        _panStartVertical = PreviewScroll.VerticalOffset;
        _panning = PreviewScroll.CaptureMouse();
        e.Handled = true;
    }

    private void PreviewScroll_OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_panning) return;

        var pos = e.GetPosition(PreviewScroll);
        PreviewScroll.ScrollToHorizontalOffset(_panStartHorizontal - (pos.X - _panStart.X));
        PreviewScroll.ScrollToVerticalOffset(_panStartVertical - (pos.Y - _panStart.Y));
    }

    private void PreviewScroll_OnPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || !_panning) return;
        PreviewScroll.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void PreviewScroll_OnLostMouseCapture(object sender, MouseEventArgs e) => _panning = false;

    private void SelectAllThatFit_OnClick(object sender, RoutedEventArgs e) => Vm.SelectAllThatFit();

    private void ClearSelection_OnClick(object sender, RoutedEventArgs e) => Vm.ClearSelection();

    /// <summary>
    /// <see cref="AtlasSlicerViewModel.ResolvedGridSize"/> is set from <see cref="ZxNext.Core.Project.ProjectState.MetatileGridSize"/>
    /// in the constructor now that it's locked up front (New Project dialog, or MainWindow's
    /// once-per-legacy-project prompt right after load) — so this is normally a no-op. It can still be
    /// null only for a legacy project whose load-time prompt got cancelled, in which case metatile-block
    /// slicing stays unavailable (the checkbox reverts) until the project is reopened.
    /// </summary>
    private void MetatileBlocksCheckBox_OnChecked(object sender, RoutedEventArgs e)
    {
        if (Vm.ResolvedGridSize is not null) return;

        MetatileBlocksCheckBox.IsChecked = false;
        MessageBox.Show("This project has no metatile size set. Close and reopen the project to be asked again.",
            "Slice into metatile blocks", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void Cancel_OnClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void Confirm_OnClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }
}
