using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ZxNext.Core.Settings;

namespace ZxNext.App.Views;

/// <summary>
/// Every window except the main one (it has its own), the busy window and message boxes remembers where it
/// was and, if it is resizable and not sized to its content, how big. Saved on close or hide, restored on
/// open. Each list then scrolls to its selected item, so a reselected item is in view.
/// Every window, the main one included, also remembers the sizes of the panes its splitters divide.
/// </summary>
public static class WindowMemory
{
    /// <summary>Called once at startup: hooks every window in the app.</summary>
    public static void Register() =>
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnLoaded));

    private static bool IsRemembered(Window window) =>
        window != Application.Current.MainWindow && window is not BusyWindow and not ScrollableMessageWindow;

    private static bool RemembersSize(Window window) =>
        window.SizeToContent == SizeToContent.Manual && window.ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip;

    /// <summary>In: a window that just loaded. Restores its geometry, hooks saving, scrolls its lists to their selection.</summary>
    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Window window || e.OriginalSource != window) return;

        RestorePanes(window);
        window.Closing += (_, _) => SavePanes(window);
        window.IsVisibleChanged += (_, args) => { if (args.NewValue is false) SavePanes(window); };

        if (!IsRemembered(window)) return;

        Restore(window);
        window.Closing += (_, _) => Save(window);
        window.IsVisibleChanged += (_, args) => { if (args.NewValue is false) Save(window); };

        window.Dispatcher.BeginInvoke(() => ScrollListsToSelection(window), DispatcherPriority.ContextIdle);
    }

    private static void Restore(Window window)
    {
        if (!AppSettingsStore.Load().WindowGeometries.TryGetValue(window.GetType().Name, out var g)) return;

        if (RemembersSize(window) && g.Width is { } w && g.Height is { } h)
        {
            window.Width = Math.Max(w, window.MinWidth);
            window.Height = Math.Max(h, window.MinHeight);
        }

        // A monitor that is gone would leave the window off screen: then it keeps its default place.
        var width = window.ActualWidth > 0 ? window.ActualWidth : window.Width;
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        var titleBar = new Rect(g.Left, g.Top, double.IsNaN(width) ? 200 : width, 30);
        titleBar.Intersect(screen);
        if (!titleBar.IsEmpty && titleBar.Width >= 100)
        {
            window.Left = g.Left;
            window.Top = g.Top;
        }

        if (g.Maximized && RemembersSize(window)) window.WindowState = WindowState.Maximized;
    }

    private static void Save(Window window)
    {
        var maximized = window.WindowState == WindowState.Maximized;
        var bounds = maximized ? window.RestoreBounds : new Rect(window.Left, window.Top, window.ActualWidth, window.ActualHeight);
        if (bounds.IsEmpty || double.IsNaN(bounds.Left)) return;

        var settings = AppSettingsStore.Load();
        settings.WindowGeometries[window.GetType().Name] = new WindowGeometry
        {
            Left = bounds.Left,
            Top = bounds.Top,
            Width = RemembersSize(window) ? bounds.Width : null,
            Height = RemembersSize(window) ? bounds.Height : null,
            Maximized = maximized
        };
        AppSettingsStore.Save(settings);
    }

    private static readonly GridLengthConverter LengthConverter = new();

    /// <summary>In: a window. Out: every grid holding a GridSplitter, in visual tree order, each once.</summary>
    private static List<Grid> SplitGrids(Window window)
    {
        var grids = new List<Grid>();
        void Walk(DependencyObject node)
        {
            if (node is GridSplitter { Parent: Grid grid } && !grids.Contains(grid)) grids.Add(grid);
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) Walk(VisualTreeHelper.GetChild(node, i));
        }
        Walk(window);
        return grids;
    }

    private static string PaneKey(Window window, int index) => $"{window.GetType().Name}#{index}";

    private static void SavePanes(Window window)
    {
        var grids = SplitGrids(window);
        if (grids.Count == 0) return;

        var settings = AppSettingsStore.Load();
        for (var i = 0; i < grids.Count; i++)
        {
            settings.PaneLayouts[PaneKey(window, i)] = new PaneLayout
            {
                Columns = grids[i].ColumnDefinitions.Select(c => LengthConverter.ConvertToInvariantString(c.Width)!).ToList(),
                Rows = grids[i].RowDefinitions.Select(r => LengthConverter.ConvertToInvariantString(r.Height)!).ToList()
            };
        }
        AppSettingsStore.Save(settings);
    }

    /// <summary>Puts back saved pane sizes. A grid whose column or row count changed since keeps its XAML sizes.</summary>
    private static void RestorePanes(Window window)
    {
        var layouts = AppSettingsStore.Load().PaneLayouts;
        var grids = SplitGrids(window);
        for (var i = 0; i < grids.Count; i++)
        {
            if (!layouts.TryGetValue(PaneKey(window, i), out var layout)) continue;
            var grid = grids[i];
            if (layout.Columns.Count != grid.ColumnDefinitions.Count || layout.Rows.Count != grid.RowDefinitions.Count) continue;

            for (var c = 0; c < layout.Columns.Count; c++)
                if (ParseLength(layout.Columns[c]) is { } w) grid.ColumnDefinitions[c].Width = w;
            for (var r = 0; r < layout.Rows.Count; r++)
                if (ParseLength(layout.Rows[r]) is { } h) grid.RowDefinitions[r].Height = h;
        }
    }

    private static GridLength? ParseLength(string text)
    {
        try { return (GridLength)LengthConverter.ConvertFromInvariantString(text)!; }
        catch (FormatException) { return null; }
    }

    /// <summary>In: a shown window. Every ListBox in it with a selected item scrolls that item into view.</summary>
    private static void ScrollListsToSelection(DependencyObject node)
    {
        if (node is ListBox { SelectedItem: { } item } list) list.ScrollIntoView(item);
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) ScrollListsToSelection(VisualTreeHelper.GetChild(node, i));
    }
}
