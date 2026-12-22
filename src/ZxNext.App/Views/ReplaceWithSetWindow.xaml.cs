using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using ZxNext.Core.Model;

namespace ZxNext.App.Views;

/// <summary>A metatile a set could take the place of, and how many map cells hold it.</summary>
public sealed record OldMetatileItem(Metatile Metatile, BitmapSource Preview, int CellCount)
{
    public string Name => Metatile.Name;
}

/// <summary>Asks which old metatiles a set replaces on the maps.</summary>
public partial class ReplaceWithSetWindow : Window
{
    public IReadOnlyList<OldMetatileItem> Chosen => MetatileList.SelectedItems.Cast<OldMetatileItem>().ToList();

    public ReplaceWithSetWindow(string setName, IReadOnlyList<OldMetatileItem> items)
    {
        InitializeComponent();
        Title = $"Replace old metatiles with '{setName}'";
        MetatileList.ItemsSource = items;
        ShowCount();
    }

    private void ShowCount()
    {
        ReplaceButton.IsEnabled = Chosen.Count > 0;
        CountText.Text = $"{Chosen.Count} metatile(s), {Chosen.Sum(c => c.CellCount)} map cell(s).";
    }

    private void MetatileList_OnSelectionChanged(object sender, SelectionChangedEventArgs e) => ShowCount();

    private void SelectShown_OnClick(object sender, RoutedEventArgs e)
    {
        foreach (var item in MetatileList.Items.Cast<OldMetatileItem>().Where(i => !MetatileList.SelectedItems.Contains(i) && ListFilter.Matches(i, NameFilter.Text.Trim())).ToList())
        {
            MetatileList.SelectedItems.Add(item);
        }
    }

    private void SelectNone_OnClick(object sender, RoutedEventArgs e) => MetatileList.SelectedItems.Clear();

    private void Replace_OnClick(object sender, RoutedEventArgs e)
    {
        var text = $"Replace {Chosen.Count} metatile(s) on {Chosen.Sum(c => c.CellCount)} map cell(s)? Pieces placed on purpose against the rule become ordinary ones. This cannot be undone.";
        if (MessageBox.Show(this, text, Title, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes) DialogResult = true;
    }
}
