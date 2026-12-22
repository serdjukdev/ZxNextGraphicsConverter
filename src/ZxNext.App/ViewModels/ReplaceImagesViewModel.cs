using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZxNext.App.Rendering;
using ZxNext.Core.AtlasSlicer;
using ZxNext.Core.Conversion;
using ZxNext.Core.Imaging;
using ZxNext.Core.Model;
using ZxNext.Core.PaletteAllocation;
using ZxNext.Core.Project;
using ZxNext.Core.Quantization;
using ZxNext.Core.Settings;

namespace ZxNext.App.ViewModels;

/// <summary>Where a new picture is cut from: a source image and the top left corner in its pixels.</summary>
public sealed record PictureSpot(SourceImageViewModel Source, int X, int Y);

/// <summary>One row of "Replace images...": a metatile or a sprite, its picture now and the one it will get.</summary>
public partial class ImagePairViewModel : ObservableObject
{
    /// <summary>Exactly one of the two is set.</summary>
    public Metatile? Metatile { get; }
    public GraphicsAsset? Sprite { get; }
    public string Name { get; }
    public BitmapSource OldPreview { get; }

    public ImagePairViewModel(Metatile metatile, ProjectState project)
    {
        Metatile = metatile;
        Name = metatile.Name;
        OldPreview = TileGridBitmapRenderer.RenderMetatile(metatile, project);
    }

    public ImagePairViewModel(GraphicsAsset sprite, ProjectState project)
    {
        Sprite = sprite;
        Name = sprite.Name;
        OldPreview = NextBitmapRenderer.Render(sprite, project);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAssigned))]
    [NotifyPropertyChangedFor(nameof(NewPreview))]
    private PictureSpot? spot;

    public bool IsAssigned => Spot is not null;

    public BitmapSource? NewPreview => Spot is { Source.Thumbnail: { } sheet } s
        ? new CroppedBitmap(sheet, new Int32Rect(s.X, s.Y, OldPreview.PixelWidth, OldPreview.PixelHeight))
        : null;
}

/// <summary>
/// Backs "Replace images...": pairs many metatiles, or many sprites, with cells of a source image. Nothing
/// in the project changes here, the owner applies <see cref="BuildPictures"/> or <see cref="BuildSpritePictures"/> after the window closes.
/// </summary>
public partial class ReplaceImagesViewModel : ObservableObject
{
    private readonly ProjectState _project;
    private readonly SourceImagesPanelViewModel _sourcePanel;
    private readonly Func<Guid, DecodedImage?> _decode;
    private readonly Dictionary<Guid, DecodedImage?> _decoded = [];
    private readonly DitherMode _dither;
    private readonly StretchMode _stretch;

    /// <summary>For Ctrl+Z: the spots each step overwrote.</summary>
    private readonly Stack<List<(ImagePairViewModel Pair, PictureSpot? Old)>> _undo = new();

    public ObservableCollection<SourceImageViewModel> Sources => _sourcePanel.Images;
    public IReadOnlyList<ImagePairViewModel> Pairs { get; }

    public bool IsSprites { get; }

    /// <summary>What the list holds, for the window's texts: "metatile" or "sprite".</summary>
    public string ItemWord => IsSprites ? "sprite" : "metatile";

    public string ListHint => $"Old picture, new picture. The highlighted {ItemWord} gets the next cell you click.";
    public string ClearHint => $"The selected {ItemWord}s keep their old picture (Delete).";
    public string MaxColorsLabel => IsSprites ? "Colours per sprite" : "Colours per tile";
    public string MaxColorsHint => $"A new {(IsSprites ? "sprite" : "8x8 tile")} with more colours is reduced to this many. Lower it when the palettes have no room.";
    public string SheetHint =>
        $"Click: one cell. Drag: cells row by row to the next {ItemWord}s, empty ones skipped. Several {ItemWord}s selected: a click gives them all the same cell. " +
        $"Wheel zooms, middle button drags the picture. Green: already used, yellow: used by the highlighted {ItemWord}.";
    public string ConfirmText => IsSprites
        ? "Sprites keep their names and indices, so maps, objects and animations stay as they are."
        : "Metatiles keep their names and indices, so maps stay as they are. Tile indices can change.";

    /// <summary>Picture size of one metatile or sprite, in pixels.</summary>
    public int CellSize { get; }

    public int MaxColorsLimit { get; }

    /// <summary>Raised when pairs, the grid or the source image changed: the sheet has to be redrawn.</summary>
    public event Action? SheetChanged;

    [ObservableProperty]
    private SourceImageViewModel? selectedSource;

    [ObservableProperty]
    private int offsetLeft;

    [ObservableProperty]
    private int offsetTop;

    [ObservableProperty]
    private int spacing;

    [ObservableProperty]
    private int maxColors;

    [ObservableProperty]
    private string planText = "";

    [ObservableProperty]
    private bool isPlanError;

    [ObservableProperty]
    private string hoverText = "";

    public int AssignedCount => Pairs.Count(p => p.IsAssigned);
    public bool HasPairs => AssignedCount > 0;

    /// <summary>In: metatiles of one Kind, the source to open on, how to get a source image's pixels.</summary>
    public ReplaceImagesViewModel(ProjectState project, SourceImagesPanelViewModel sourcePanel, IReadOnlyList<Metatile> metatiles, Func<Guid, DecodedImage?> decode)
        : this(project, sourcePanel, decode, metatiles.Select(m => new ImagePairViewModel(m, project)).ToList(),
            metatiles[0].GridSize * 8, MetatileImageReplacer.TileCategoryOf(metatiles[0]))
    {
    }

    /// <summary>In: sprites of one category, the source to open on, how to get a source image's pixels.</summary>
    public ReplaceImagesViewModel(ProjectState project, SourceImagesPanelViewModel sourcePanel, IReadOnlyList<GraphicsAsset> sprites, Func<Guid, DecodedImage?> decode)
        : this(project, sourcePanel, decode, sprites.Select(s => new ImagePairViewModel(s, project)).ToList(),
            sprites[0].Width, sprites[0].Category)
    {
    }

    private ReplaceImagesViewModel(ProjectState project, SourceImagesPanelViewModel sourcePanel, Func<Guid, DecodedImage?> decode,
        IReadOnlyList<ImagePairViewModel> pairs, int cellSize, AssetCategory category)
    {
        _project = project;
        _sourcePanel = sourcePanel;
        _decode = decode;
        var settings = AppSettingsStore.Load();
        _dither = settings.DefaultDitherMode ?? DitherMode.None;
        _stretch = settings.DefaultStretchMode ?? StretchMode.Off;

        Pairs = pairs;
        CellSize = cellSize;
        IsSprites = category.IsSprite();
        MaxColorsLimit = category.UsesPaletteBank() ? PaletteBank.SlotUsableColors : category.FlatPaletteCapacity() - 1;
        maxColors = MaxColorsLimit;
        selectedSource = sourcePanel.SelectedImage ?? Sources.LastOrDefault();
        UpdatePlan();
    }

    public AtlasSliceParameters Grid => new()
    {
        CellWidth = CellSize,
        CellHeight = CellSize,
        OffsetLeft = Math.Max(0, OffsetLeft),
        OffsetTop = Math.Max(0, OffsetTop),
        Spacing = Math.Max(0, Spacing)
    };

    public IReadOnlyList<PixelRect> Cells() => SelectedSource is { } s ? Grid.ComputeCellRects(s.Width, s.Height) : [];

    /// <summary>In: source pixel. Out: cell index in <see cref="Cells"/>, -1 = none.</summary>
    public int CellAt(double x, double y) => SelectedSource is { } s ? Grid.IndexOfCellAt(x, y, s.Width, s.Height) : -1;

    /// <summary>Metatiles that take their picture from this cell of the shown sheet.</summary>
    public IEnumerable<ImagePairViewModel> PairsAt(PixelRect cell) =>
        Pairs.Where(p => p.Spot is { } s && s.Source == SelectedSource && s.X == cell.X && s.Y == cell.Y);

    public bool IsEmpty(PixelRect cell)
    {
        if (SelectedSource is not { } source || Decode(source) is not { } image) return true;
        for (var y = cell.Y; y < cell.Y + cell.Height; y++)
        {
            for (var x = cell.X; x < cell.X + cell.Width; x++)
            {
                if (image.Rgba32[(y * image.Width + x) * 4 + 3] >= 128) return false;
            }
        }
        return true;
    }

    /// <summary>In: metatiles and the cell each one gets (null = keep its old picture). One Ctrl+Z step.</summary>
    public void Assign(IReadOnlyList<(ImagePairViewModel Pair, PixelRect? Cell)> items)
    {
        if (items.Count == 0 || SelectedSource is not { } source) return;
        _undo.Push(items.Select(i => (i.Pair, i.Pair.Spot)).ToList());
        foreach (var (pair, cell) in items) pair.Spot = cell is { } c ? new PictureSpot(source, c.X, c.Y) : null;
        OnPairsChanged();
    }

    /// <summary>Out: the metatiles the undone step had changed.</summary>
    public IReadOnlyList<ImagePairViewModel> Undo()
    {
        if (!_undo.TryPop(out var step)) return [];
        foreach (var (pair, old) in step) pair.Spot = old;
        OnPairsChanged();
        return step.Select(s => s.Pair).ToList();
    }

    private void OnPairsChanged()
    {
        OnPropertyChanged(nameof(AssignedCount));
        OnPropertyChanged(nameof(HasPairs));
        SheetChanged?.Invoke();
    }

    public MetatileBatchSettings Settings => new(_dither, _stretch, Math.Clamp(MaxColors, 1, MaxColorsLimit));

    public List<MetatilePicture> BuildPictures()
    {
        var pictures = new List<MetatilePicture>();
        foreach (var pair in Pairs)
        {
            if (pair is not { Metatile: { } metatile, Spot: { } spot } || Decode(spot.Source) is not { } image) continue;
            pictures.Add(new MetatilePicture(metatile, spot.Source.Model, image.Rgba32, image.Width, image.Height, spot.X, spot.Y));
        }
        return pictures;
    }

    public List<SpritePicture> BuildSpritePictures()
    {
        var pictures = new List<SpritePicture>();
        foreach (var pair in Pairs)
        {
            if (pair is not { Sprite: { } sprite, Spot: { } spot } || Decode(spot.Source) is not { } image) continue;
            pictures.Add(new SpritePicture(sprite, spot.Source.Model, image.Rgba32, image.Width, image.Height, spot.X, spot.Y));
        }
        return pictures;
    }

    /// <summary>Works out what the current pairs would do and shows it. Out: false when it cannot be done.</summary>
    public bool UpdatePlan()
    {
        IsPlanError = false;
        if (!HasPairs)
        {
            PlanText = "No pairs yet: click a cell of the new picture to give it to the highlighted " + ItemWord + ".";
            return false;
        }

        var prefix = $"{AssignedCount} of {Pairs.Count} paired.";
        if (IsSprites) return UpdateSpritePlan(prefix);

        var plan = MetatileBatchReplacer.Plan(_project, BuildPictures(), Settings);
        if (plan.Error is { } error)
        {
            IsPlanError = true;
            PlanText = $"{prefix} {error}";
            return false;
        }

        var newTiles = plan.Replaced.Count + plan.Created.Count;
        var freed = plan.Replaced.Count + plan.Removed.Count;
        var text = $"{prefix} {plan.MetatilesChanged} metatile(s) change, {newTiles} new tile(s), {freed} old one(s) freed";
        if (plan.FreeTileSlots is { } free) text += $", {free} slot(s) free afterwards";
        text += ".";
        if (plan.ReducedTiles > 0) text += $" {plan.ReducedTiles} tile(s) are reduced to {Settings.MaxColors} colours.";
        if (plan.CellsLeavingAnimation > 0) text += $" {plan.CellsLeavingAnimation} cell(s) stop being animated.";
        PlanText = text;
        return true;
    }

    private bool UpdateSpritePlan(string prefix)
    {
        var plan = SpriteBatchReplacer.Plan(_project, BuildSpritePictures(), Settings.MaxColors);
        if (plan.Error is { } error)
        {
            IsPlanError = true;
            PlanText = $"{prefix} {error}";
            return false;
        }

        var text = $"{prefix} {plan.Replaced.Count} sprite(s) get a new picture.";
        if (plan.PalettesUsed is { } used) text += $" {used} of {PaletteBank.MaxSlots} palettes used afterwards.";
        if (plan.ReducedSprites > 0) text += $" {plan.ReducedSprites} sprite(s) are reduced to {Settings.MaxColors} colours.";
        PlanText = text;
        return true;
    }

    private DecodedImage? Decode(SourceImageViewModel source)
    {
        if (!_decoded.TryGetValue(source.Model.Id, out var image)) _decoded[source.Model.Id] = image = _decode(source.Model.Id);
        return image;
    }

    partial void OnSelectedSourceChanged(SourceImageViewModel? value) => SheetChanged?.Invoke();
    partial void OnOffsetLeftChanged(int value) => SheetChanged?.Invoke();
    partial void OnOffsetTopChanged(int value) => SheetChanged?.Invoke();
    partial void OnSpacingChanged(int value) => SheetChanged?.Invoke();
    partial void OnMaxColorsChanged(int value) => SheetChanged?.Invoke();

    /// <summary>Adds a file to the project's source images and shows it.</summary>
    [RelayCommand]
    private void Browse()
    {
        if (_sourcePanel.BrowseForFile()) SelectedSource = Sources.LastOrDefault();
    }
}
