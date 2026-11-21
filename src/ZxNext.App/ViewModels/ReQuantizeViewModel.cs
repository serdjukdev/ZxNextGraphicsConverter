using CommunityToolkit.Mvvm.ComponentModel;
using ZxNext.Core.Quantization;

namespace ZxNext.App.ViewModels;

/// <summary>Backs the "Re-quantize" dialog: pick a (possibly new) dithering mode and brightness stretch, and re-run conversion for one already-placed tile/sprite from its original source region.</summary>
public partial class ReQuantizeViewModel : ObservableObject
{
    public IReadOnlyList<DitherMode> AvailableDitherModes { get; } = Enum.GetValues<DitherMode>();
    public IReadOnlyList<StretchMode> AvailableStretchModes { get; } = Enum.GetValues<StretchMode>();

    [ObservableProperty]
    private DitherMode selectedDitherMode;

    [ObservableProperty]
    private StretchMode selectedStretchMode;

    public string Description { get; }

    /// <summary>True for a 16-colour category: shows the "may no longer fit" warning under Stretch.</summary>
    public bool ShowSixteenColourHint { get; }

    public ReQuantizeViewModel(DitherMode currentMode, StretchMode currentStretch, bool sixteenColourCategory,
        string description = "Re-converts this tile/sprite from its original source region, replacing its current pixels.")
    {
        SelectedDitherMode = currentMode;
        SelectedStretchMode = currentStretch;
        ShowSixteenColourHint = sixteenColourCategory;
        Description = description;
    }
}
