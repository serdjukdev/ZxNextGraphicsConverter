using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ZxNext.App.Views;

/// <summary>Zoom and pan of a picture in a ScrollViewer: wheel zooms around the cursor, middle button drags, <see cref="Fit"/> shows it whole.</summary>
public sealed class SheetZoom
{
    private static readonly double[] Steps = [0.125, 0.25, 0.5, 1, 2, 3, 4, 6, 8, 12, 16, 24, 32];

    private readonly ScrollViewer _scroll;
    private readonly FrameworkElement _host;
    private readonly Action _scaleChanged;

    /// <summary>Zoom picked with the wheel; null = fit, following the window size.</summary>
    private double? _choice;
    private bool _panning;
    private Point _panStart;
    private double _panHorizontal, _panVertical;

    public double Scale { get; private set; } = 1;

    /// <summary>In: the viewer, the element inside it that has the picture's size, what to do after the zoom changed.</summary>
    public SheetZoom(ScrollViewer scroll, FrameworkElement host, Action scaleChanged)
    {
        (_scroll, _host, _scaleChanged) = (scroll, host, scaleChanged);
        scroll.SizeChanged += (_, _) => { if (_choice is null) Apply(); };
        scroll.PreviewMouseWheel += OnWheel;
        scroll.PreviewMouseDown += OnDown;
        scroll.PreviewMouseMove += OnMove;
        scroll.PreviewMouseUp += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Middle || !_panning) return;
            scroll.ReleaseMouseCapture();
            e.Handled = true;
        };
        scroll.LostMouseCapture += (_, _) => _panning = false;
    }

    /// <summary>In: picture size in pixels. Shows it whole.</summary>
    public void Show(int width, int height)
    {
        _host.Width = width;
        _host.Height = height;
        Fit();
    }

    public void Fit()
    {
        _choice = null;
        Apply();
    }

    private void Apply()
    {
        Scale = _choice ?? FitScale();
        _host.LayoutTransform = new ScaleTransform(Scale, Scale);
        _scaleChanged();
    }

    private double FitScale()
    {
        if (!(_host.Width > 0) || !(_host.Height > 0)) return 1;
        var fit = Math.Min(Math.Max(1, _scroll.ActualWidth - 6) / _host.Width, Math.Max(1, _scroll.ActualHeight - 6) / _host.Height);
        return Math.Clamp(fit >= 1 ? Math.Floor(fit) : fit, 0.05, Steps[^1]);
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        if (_panning || e.LeftButton == MouseButtonState.Pressed) return;
        var next = e.Delta > 0 ? Steps.FirstOrDefault(z => z > Scale * 1.001) : Steps.LastOrDefault(z => z < Scale * 0.999);
        if (next == 0) return;

        var inPicture = e.GetPosition(_host);
        var inView = e.GetPosition(_scroll);
        _choice = next;
        Apply();
        _scroll.UpdateLayout(); // the new scroll range exists only after layout
        _scroll.ScrollToHorizontalOffset(inPicture.X * Scale - inView.X);
        _scroll.ScrollToVerticalOffset(inPicture.Y * Scale - inView.Y);
    }

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || e.LeftButton == MouseButtonState.Pressed) return;
        _panStart = e.GetPosition(_scroll);
        (_panHorizontal, _panVertical) = (_scroll.HorizontalOffset, _scroll.VerticalOffset);
        _panning = _scroll.CaptureMouse();
        e.Handled = true;
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (!_panning) return;
        var pos = e.GetPosition(_scroll);
        _scroll.ScrollToHorizontalOffset(_panHorizontal - (pos.X - _panStart.X));
        _scroll.ScrollToVerticalOffset(_panVertical - (pos.Y - _panStart.Y));
    }
}
