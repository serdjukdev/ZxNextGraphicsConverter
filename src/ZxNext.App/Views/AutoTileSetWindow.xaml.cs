using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ZxNext.App.ViewModels;

namespace ZxNext.App.Views;

/// <summary>Edits one set: see <see cref="AutoTileSetViewModel"/>. True result = save the draft.</summary>
public partial class AutoTileSetWindow : Window
{
    private AutoTileSetViewModel Vm => (AutoTileSetViewModel)DataContext;

    /// <summary>Cell of the try field the button is held over, so one cell is not handled twice.</summary>
    private int _lastTryCell = -1;

    /// <summary>What saving adds is worked out a moment after the last change, so quick clicks stay quick.</summary>
    private readonly DispatcherTimer _planTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    public AutoTileSetWindow()
    {
        InitializeComponent();
        _planTimer.Tick += (_, _) => { _planTimer.Stop(); Vm.UpdatePlan(); };
        Closed += (_, _) => _planTimer.Stop();
        DataContextChanged += (_, _) =>
        {
            Title = $"Set '{Vm.Draft.Name}'";
            Vm.Changed += Redraw;
            Redraw();
        };
    }

    private void Redraw()
    {
        _planTimer.Stop();
        _planTimer.Start();
        SampleField.SelectedMask = Vm.SelectedMask;
        SampleField.Show(Vm.SampleColumns, Vm.SampleRows, Vm.SampleCells, Vm.SampleMaskAt, Vm.SlotPicture);
        TryField.Show(AutoTileSetViewModel.TryColumns, AutoTileSetViewModel.TryRows, Vm.TryCells, Vm.TryMaskAt, Vm.MapPicture);
    }

    private void SampleField_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var cell = SampleField.CellAt(e.GetPosition(SampleField));
        if (cell >= 0 && Vm.SampleCells[cell]) Vm.SelectedMask = Vm.SampleMaskAt(cell);
    }

    private void TryField_OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        var cell = TryField.CellAt(e.GetPosition(TryField));
        _lastTryCell = cell;
        if (cell < 0) return;
        if (e.ChangedButton == MouseButton.Right) Vm.SetTryCell(cell, false);
        else if (e.ChangedButton == MouseButton.Left)
        {
            if (Vm.TryCells[cell]) Vm.SelectedMask = Vm.TryMaskAt(cell);
            else Vm.SetTryCell(cell, true);
        }
    }

    private void TryField_OnMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed && e.RightButton != MouseButtonState.Pressed) return;
        var cell = TryField.CellAt(e.GetPosition(TryField));
        if (cell < 0 || cell == _lastTryCell) return;
        _lastTryCell = cell;
        Vm.SetTryCell(cell, e.LeftButton == MouseButtonState.Pressed);
    }

    private void Metatile_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: SetMetatileViewModel item }) Vm.Place(item, Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
    }

    private void Variant_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: SetVariantViewModel variant }) Vm.Remove(variant);
    }

    private void ClearSlot_OnClick(object sender, RoutedEventArgs e) => Vm.ClearSlot();

    private void Undo_OnClick(object sender, RoutedEventArgs e) => Vm.Undo();

    private void FromPicture_OnClick(object sender, RoutedEventArgs e)
    {
        if (Vm.OpenPicture() is not { } picture) return;
        var window = new SetPictureWindow { DataContext = picture, Owner = this };
        if (window.ShowDialog() == true && picture.BuildImport() is { } import) Vm.AddPictures(import);
    }

    private void Learn_OnClick(object sender, RoutedEventArgs e)
    {
        var candidates = Vm.LearnCandidates();
        if (candidates.Count == 0)
        {
            Vm.MessageText = "The selected area has no metatiles this set could use.";
            return;
        }
        var dialog = new LearnPiecesWindow(candidates) { Owner = this };
        if (dialog.ShowDialog() == true) Vm.Learn(dialog.Filled);
    }

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox) return;
        if (e.Key == Key.Delete) Vm.ClearSlot();
        else if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control) Vm.Undo();
        else return;
        e.Handled = true;
    }

    private void Save_OnClick(object sender, RoutedEventArgs e)
    {
        _planTimer.Stop();
        if (Vm.UpdatePlan()) DialogResult = true;
        else MessageBox.Show(this, $"The set cannot be saved: {Vm.PlanText}", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
