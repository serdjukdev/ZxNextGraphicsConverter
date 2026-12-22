using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ZxNext.App.ViewModels;
using ZxNext.Core.AtlasSlicer;

namespace ZxNext.App.Views;

/// <summary>Picks the pieces of a set from a source image, see <see cref="SetPictureViewModel"/>. True result = use them.</summary>
public partial class SetPictureWindow : Window
{
    private readonly SheetZoom _zoom;
    private SourceImageViewModel? _shownSource;

    /// <summary>Cells where a drag started and is now; null = no drag.</summary>
    private int? _dragStart;
    private int _dragEnd;

    private SetPictureViewModel Vm => (SetPictureViewModel)DataContext;

    public SetPictureWindow()
    {
        InitializeComponent();
        _zoom = new SheetZoom(SheetScroll, SheetHost, OnZoomChanged);
        DataContextChanged += (_, _) =>
        {
            Vm.Changed += OnChanged;
            ShowSource();
        };
    }

    private void OnChanged()
    {
        if (Vm.SelectedSource != _shownSource) ShowSource();
        else Draw();
    }

    private void ShowSource()
    {
        _shownSource = Vm.SelectedSource;
        _dragStart = null;
        _zoom.Show(_shownSource?.Width ?? 0, _shownSource?.Height ?? 0);
    }

    private void OnZoomChanged()
    {
        ZoomLabel.Text = $"{_zoom.Scale * 100:0}%";
        if (DataContext is SetPictureViewModel) Draw();
    }

    private void Fit_OnClick(object sender, RoutedEventArgs e) => _zoom.Fit();

    private void SheetHost_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var pos = e.GetPosition(SheetHost);
        var cell = Vm.CellAt(pos.X, pos.Y);
        if (cell < 0 || !SheetHost.CaptureMouse()) return;
        _dragStart = _dragEnd = cell;
        e.Handled = true;
    }

    private void SheetHost_OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStart is null) return;
        var pos = e.GetPosition(SheetHost);
        var cell = Vm.CellAt(pos.X, pos.Y);
        if (cell < 0 || cell == _dragEnd) return;
        _dragEnd = cell;
        DrawDrag();
    }

    private void SheetHost_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragStart is not { } start) return;
        var end = _dragEnd;
        SheetHost.ReleaseMouseCapture(); // clears the drag
        e.Handled = true;
        if (start != end) Vm.SetArea(CellsBetween(start, end));
        else Vm.Click(Vm.Cells()[start]);
    }

    private void SheetHost_OnLostMouseCapture(object sender, MouseEventArgs e)
    {
        _dragStart = null;
        DrawDrag();
    }

    private void Use_OnClick(object sender, RoutedEventArgs e) => DialogResult = true;

    private List<PixelRect> CellsBetween(int a, int b)
    {
        var cells = Vm.Cells();
        if (a >= cells.Count || b >= cells.Count) return [];
        int left = Math.Min(cells[a].X, cells[b].X), right = Math.Max(cells[a].X, cells[b].X);
        int top = Math.Min(cells[a].Y, cells[b].Y), bottom = Math.Max(cells[a].Y, cells[b].Y);
        return cells.Where(c => c.X >= left && c.X <= right && c.Y >= top && c.Y <= bottom).ToList();
    }

    private void Draw()
    {
        Outline(GridCells, Vm.Cells(), 1);
        Outline(EmptyCells, Vm.EmptyCells, 1);
        Outline(UnknownCells, Vm.UnknownCells, 1);
        Outline(FoundCells, Vm.FoundCells, 1);
        Outline(ClickedCells, Vm.ClickedCells, 3);
        Outline(AreaOutline, Around(Vm.Area), 2);
        DrawDrag();
    }

    private void DrawDrag() => Outline(DraggedArea, _dragStart is { } start && start != _dragEnd ? Around(CellsBetween(start, _dragEnd)) : [], 2);

    /// <summary>One rectangle around all the cells.</summary>
    private static List<PixelRect> Around(IReadOnlyList<PixelRect> cells)
    {
        if (cells.Count == 0) return [];
        int left = cells.Min(c => c.X), top = cells.Min(c => c.Y);
        return [new PixelRect(left, top, cells.Max(c => c.X + c.Width) - left, cells.Max(c => c.Y + c.Height) - top)];
    }

    /// <summary>In: a shape, the rectangles it outlines, the line width in screen pixels. Lines are drawn inside.</summary>
    private void Outline(System.Windows.Shapes.Path shape, IReadOnlyList<PixelRect> rects, double width)
    {
        var line = Math.Min(width / _zoom.Scale, Vm.CellSize / 4.0);
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            foreach (var r in rects)
            {
                double left = r.X + line / 2, top = r.Y + line / 2, right = r.X + r.Width - line / 2, bottom = r.Y + r.Height - line / 2;
                context.BeginFigure(new Point(left, top), isFilled: true, isClosed: true);
                context.PolyLineTo([new Point(right, top), new Point(right, bottom), new Point(left, bottom)], isStroked: true, isSmoothJoin: false);
            }
        }
        geometry.Freeze();
        shape.StrokeThickness = line;
        shape.Data = geometry;
    }
}
