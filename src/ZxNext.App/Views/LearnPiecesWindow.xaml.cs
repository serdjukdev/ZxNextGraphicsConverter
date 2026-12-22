using System.Windows;
using System.Windows.Controls;
using ZxNext.App.ViewModels;
using ZxNext.Core.Model;

namespace ZxNext.App.Views;

/// <summary>Asks which metatiles of the selected area belong to the set.</summary>
public partial class LearnPiecesWindow : Window
{
    public IReadOnlyList<Metatile> Filled => PieceList.SelectedItems.Cast<SetMetatileViewModel>().Select(i => i.Metatile).ToList();

    /// <summary>In: the metatiles and whether each starts highlighted.</summary>
    public LearnPiecesWindow(IReadOnlyList<(SetMetatileViewModel Item, bool Filled)> candidates)
    {
        InitializeComponent();
        PieceList.ItemsSource = candidates.Select(c => c.Item).ToList();
        foreach (var (item, filled) in candidates)
        {
            if (filled) PieceList.SelectedItems.Add(item);
        }
        LearnButton.IsEnabled = PieceList.SelectedItems.Count > 0;
    }

    private void PieceList_OnSelectionChanged(object sender, SelectionChangedEventArgs e) => LearnButton.IsEnabled = PieceList.SelectedItems.Count > 0;

    private void Learn_OnClick(object sender, RoutedEventArgs e) => DialogResult = true;
}
