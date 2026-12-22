using System.Windows;
using System.Windows.Media;
using ZxNext.Core.Conversion;

namespace ZxNext.App.Views;

/// <summary>
/// Draws a grid of filled and empty cells with the pieces of a set, as big as fits. A filled cell without
/// a picture shows a scheme of itself: light where it is filled, dark where it is not.
/// </summary>
public sealed class PieceField : FrameworkElement
{
    private static readonly Brush EmptyBrush = Frozen(Color.FromRgb(0x22, 0x22, 0x22));
    private static readonly Brush DarkBrush = Frozen(Color.FromRgb(0x3A, 0x3F, 0x4A));
    private static readonly Brush LightBrush = Frozen(Color.FromRgb(0x9A, 0xB4, 0xD8));
    private static readonly Brush LineBrush = Frozen(Color.FromArgb(0x50, 0xFF, 0xFF, 0xFF));

    public int Columns { get; private set; } = 1;
    public int Rows { get; private set; } = 1;
    private bool[] _filled = [false];
    private Func<int, byte> _maskAt = _ => 0;
    private Func<byte, int, ImageSource?> _picture = (_, _) => null;

    /// <summary>Cells with this mask get a yellow frame; null = none.</summary>
    public byte? SelectedMask { get; set; }

    public PieceField() => RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);

    /// <summary>In: size, the filled cells (kept by reference), the mask of a cell, the picture for a mask and cell.</summary>
    public void Show(int columns, int rows, bool[] filled, Func<int, byte> maskAt, Func<byte, int, ImageSource?> picture)
    {
        (Columns, Rows, _filled, _maskAt, _picture) = (columns, rows, filled, maskAt, picture);
        InvalidateMeasure();
        InvalidateVisual();
    }

    /// <summary>Out: cell under a point of this element, -1 = none.</summary>
    public int CellAt(Point point)
    {
        var size = CellSize(RenderSize);
        if (size <= 0 || point.X < 0 || point.Y < 0) return -1;
        int col = (int)(point.X / size), row = (int)(point.Y / size);
        return col < Columns && row < Rows ? row * Columns + col : -1;
    }

    private double CellSize(Size space) => Math.Floor(Math.Min(space.Width / Columns, space.Height / Rows));

    protected override Size MeasureOverride(Size available)
    {
        var size = double.IsInfinity(available.Width) || double.IsInfinity(available.Height) ? 32 : Math.Max(8, CellSize(available));
        return new Size(size * Columns, size * Rows);
    }

    protected override Size ArrangeOverride(Size final) => final;

    protected override void OnRender(DrawingContext dc)
    {
        var size = CellSize(RenderSize);
        if (size <= 0) return;
        var line = new Pen(LineBrush, 1);
        var frame = new Pen(Brushes.Yellow, 2);
        dc.DrawRectangle(EmptyBrush, null, new Rect(0, 0, size * Columns, size * Rows));

        for (var cell = 0; cell < _filled.Length; cell++)
        {
            if (!_filled[cell]) continue;
            var rect = new Rect(cell % Columns * size, cell / Columns * size, size, size);
            var mask = _maskAt(cell);
            if (_picture(mask, cell) is { } picture) dc.DrawImage(picture, rect);
            else DrawScheme(dc, rect, mask);
        }
        for (var col = 0; col <= Columns; col++) dc.DrawLine(line, new Point(col * size, 0), new Point(col * size, Rows * size));
        for (var row = 0; row <= Rows; row++) dc.DrawLine(line, new Point(0, row * size), new Point(Columns * size, row * size));

        if (SelectedMask is not { } selected) return;
        for (var cell = 0; cell < _filled.Length; cell++)
        {
            if (_filled[cell] && _maskAt(cell) == selected) dc.DrawRectangle(null, frame, new Rect(cell % Columns * size + 1, cell / Columns * size + 1, size - 2, size - 2));
        }
    }

    private static void DrawScheme(DrawingContext dc, Rect rect, byte mask)
    {
        dc.DrawRectangle(DarkBrush, null, rect);
        double edge = Math.Round(rect.Width / 4), middle = rect.Width - 2 * edge;
        dc.DrawRectangle(LightBrush, null, new Rect(rect.X + edge, rect.Y + edge, middle, middle));
        foreach (var (bit, dx, dy) in AutoTiler.Neighbours)
        {
            if ((mask & bit) == 0) continue;
            dc.DrawRectangle(LightBrush, null, new Rect(
                rect.X + (dx < 0 ? 0 : dx == 0 ? edge : edge + middle), rect.Y + (dy < 0 ? 0 : dy == 0 ? edge : edge + middle),
                dx == 0 ? middle : edge, dy == 0 ? middle : edge));
        }
    }

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
