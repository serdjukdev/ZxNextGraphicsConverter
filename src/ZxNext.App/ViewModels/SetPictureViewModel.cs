using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZxNext.Core.AtlasSlicer;
using ZxNext.Core.Conversion;
using ZxNext.Core.Imaging;
using ZxNext.Core.Model;

namespace ZxNext.App.ViewModels;

/// <summary>How the cells of a picture are told apart, see <see cref="SetPictureReader"/>.</summary>
public enum SetPictureMode { Edges, Outline, Position, ByHand }

/// <summary>What the picture window found. Cells: one per different picture. Pieces: mask to indices in Cells.</summary>
public sealed record SetPictureImport(SourceImageViewModel Source, DecodedImage Image, IReadOnlyList<PixelRect> Cells, IReadOnlyDictionary<byte, List<int>> Pieces);

/// <summary>Backs "From picture..." of the set window: an area of a source image, and which piece each of its cells is.</summary>
public partial class SetPictureViewModel : ObservableObject
{
    private readonly SourceImagesPanelViewModel _sourcePanel;
    private readonly Func<Guid, DecodedImage?> _decode;
    private readonly Dictionary<Guid, DecodedImage?> _decoded = [];

    private SetPictureReader? _reader;
    private List<PixelRect> _areaCells = [];
    private int _areaColumns;
    private int? _solid;
    private readonly HashSet<int> _empty = [];
    private readonly HashSet<int> _filled = [];

    public ObservableCollection<SourceImageViewModel> Sources => _sourcePanel.Images;
    public int CellSize { get; }

    /// <summary>Raised when the sheet has to be redrawn.</summary>
    public event Action? Changed;

    [ObservableProperty]
    private SourceImageViewModel? selectedSource;

    [ObservableProperty]
    private int offsetLeft;

    [ObservableProperty]
    private int offsetTop;

    [ObservableProperty]
    private int spacing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HintText))]
    [NotifyPropertyChangedFor(nameof(IsEdges))]
    [NotifyPropertyChangedFor(nameof(IsOutline))]
    [NotifyPropertyChangedFor(nameof(IsPosition))]
    [NotifyPropertyChangedFor(nameof(IsByHand))]
    private SetPictureMode mode;

    [ObservableProperty]
    private string resultText = "";

    [ObservableProperty]
    private bool canUse;

    // For the radio buttons.
    public bool IsEdges { get => Mode == SetPictureMode.Edges; set { if (value) Mode = SetPictureMode.Edges; } }
    public bool IsOutline { get => Mode == SetPictureMode.Outline; set { if (value) Mode = SetPictureMode.Outline; } }
    public bool IsPosition { get => Mode == SetPictureMode.Position; set { if (value) Mode = SetPictureMode.Position; } }
    public bool IsByHand { get => Mode == SetPictureMode.ByHand; set { if (value) Mode = SetPictureMode.ByHand; } }

    public string HintText => _areaCells.Count == 0
        ? "1. Drag over the part of the picture that holds the pieces."
        : Mode switch
        {
            SetPictureMode.Edges when _solid is null => "2. Click one solid piece: filled to every edge, no border on it. The others are compared with it, in any order.",
            SetPictureMode.Edges => "3. Click any cell to leave it out (red) or take it back. Click the yellow one to pick another solid piece.",
            SetPictureMode.Outline => "2. Click an empty cell (not needed when the background is transparent). A piece joins on the sides where its drawing reaches the edge of the cell. Click a red cell to take it back.",
            SetPictureMode.Position => "2. Click an empty cell, like floor; cells in the same colours follow. Click a red cell to take it back. The walls have to be drawn as on a map, with an empty cell around them.",
            _ => "2. Click any cell to leave it out (red) or take it back. The rest goes to the list of the set window: put the pictures into the pieces there."
        };

    /// <summary>Cells of the area by what they turned out to be, for drawing.</summary>
    public IReadOnlyList<PixelRect> Area => _areaCells;
    public IReadOnlyList<PixelRect> FoundCells { get; private set; } = [];
    public IReadOnlyList<PixelRect> EmptyCells { get; private set; } = [];

    /// <summary>Taken, but the program does not know which piece they are.</summary>
    public IReadOnlyList<PixelRect> UnknownCells { get; private set; } = [];
    public IReadOnlyList<PixelRect> ClickedCells { get; private set; } = [];

    private byte?[] _masks = [];

    public SetPictureViewModel(SourceImagesPanelViewModel sourcePanel, Func<Guid, DecodedImage?> decode, int cellSize)
    {
        _sourcePanel = sourcePanel;
        _decode = decode;
        CellSize = cellSize;
        selectedSource = sourcePanel.SelectedImage ?? Sources.LastOrDefault();
    }

    private AtlasSliceParameters Grid => new()
    {
        CellWidth = CellSize, CellHeight = CellSize, OffsetLeft = Math.Max(0, OffsetLeft), OffsetTop = Math.Max(0, OffsetTop), Spacing = Math.Max(0, Spacing)
    };

    public IReadOnlyList<PixelRect> Cells() => SelectedSource is { } s ? Grid.ComputeCellRects(s.Width, s.Height) : [];

    /// <summary>In: source pixel. Out: cell index in <see cref="Cells"/>, -1 = none.</summary>
    public int CellAt(double x, double y) => SelectedSource is { } s ? Grid.IndexOfCellAt(x, y, s.Width, s.Height) : -1;

    /// <summary>In: the cells of a dragged rectangle, row by row.</summary>
    public void SetArea(List<PixelRect> cells)
    {
        ClearArea();
        if (cells.Count > 0 && Decode() is { } image)
        {
            _areaCells = cells;
            _areaColumns = cells.TakeWhile(c => c.Y == cells[0].Y).Count();
            _reader = new SetPictureReader(image.Rgba32, image.Width, cells, _areaColumns);
        }
        Recognize();
    }

    /// <summary>In: a clicked cell. Out: false when it is outside the area.</summary>
    public bool Click(PixelRect cell)
    {
        var index = _areaCells.IndexOf(cell);
        if (index < 0 || _reader is null) return false;
        if (Mode == SetPictureMode.Edges && (_solid is null || _solid == index))
        {
            _solid = _solid is null ? index : null;
        }
        else
        {
            var alike = _reader.FirstAlike();
            if (EmptyCells.Contains(cell))
            {
                _empty.RemoveWhere(e => alike[e] == alike[index]);
                if (FindEmpty(_reader)[index]) _filled.Add(index);
            }
            else
            {
                _filled.RemoveWhere(f => alike[f] == alike[index]);
                _empty.Add(index);
            }
        }
        Recognize();
        return true;
    }

    /// <summary>
    /// Which cells are left out. Pipes and finished drawings: a click takes other cells in the same colours
    /// along. Otherwise only the same picture, because there pieces and background can share all their colours.
    /// </summary>
    private bool[] FindEmpty(SetPictureReader reader)
    {
        if (Mode is SetPictureMode.Outline or SetPictureMode.Position) return reader.FindEmpty(_empty, _filled);
        var alike = reader.FirstAlike();
        var empty = _empty.Select(e => alike[e]).ToHashSet();
        var filled = _filled.Select(f => alike[f]).ToHashSet();
        return alike.Select((first, i) => !filled.Contains(first) && (empty.Contains(first) || reader.IsTransparent(i))).ToArray();
    }

    private void Recognize()
    {
        OnPropertyChanged(nameof(HintText));
        _masks = [];
        FoundCells = EmptyCells = UnknownCells = ClickedCells = [];
        ResultText = "";
        CanUse = false;
        if (_reader is { } reader)
        {
            var empty = FindEmpty(reader);
            var ready = Mode switch { SetPictureMode.Edges => _solid is not null, SetPictureMode.ByHand => true, _ => empty.Contains(true) };
            _masks = !ready ? [] : Mode switch
            {
                SetPictureMode.Edges => reader.MasksByEdges(_solid!.Value).Select((m, i) => empty[i] ? null : m).ToArray(),
                SetPictureMode.Outline => reader.MasksByOutline(empty),
                SetPictureMode.Position => reader.MasksByPosition(empty),
                _ => new byte?[reader.Count]
            };
            UnknownCells = _areaCells.Where((_, i) => i < _masks.Length && _masks[i] is null && !empty[i]).ToList();
            FoundCells = _areaCells.Where((_, i) => i < _masks.Length && _masks[i] is not null).ToList();
            EmptyCells = _areaCells.Where((_, i) => empty[i]).ToList();
            ClickedCells = Mode == SetPictureMode.Edges && _solid is { } sample ? [_areaCells[sample]] : [];
            CanUse = ready;
            if (ready) ResultText = Describe(BuildImport());
        }
        Changed?.Invoke();
    }

    private string Describe(SetPictureImport? import)
    {
        if (import is null) return "";
        if (Mode == SetPictureMode.ByHand) return $"{import.Cells.Count} different picture(s) go to the list of the set window.";
        var several = import.Pieces.Values.Count(p => p.Count > 1);
        return $"Found {import.Pieces.Count} of {AutoTiler.AllMasks.Count} pieces (green)." +
            (several > 0 ? $" {several} of them have several pictures, used at random." : "") +
            (UnknownCells.Count > 0 ? $" {UnknownCells.Count} cell(s) are not recognised (orange): they go to the list of the set window, to be put in by hand." : "");
    }

    /// <summary>Out: the different pictures of the area, the empty ones left out, and where each goes. Null when nothing is picked.</summary>
    public SetPictureImport? BuildImport()
    {
        if (_reader is not { } reader || SelectedSource is not { } source || Decode() is not { } image) return null;
        var alike = reader.FirstAlike();
        var empty = EmptyCells.ToHashSet();
        var firsts = Enumerable.Range(0, reader.Count).Where(i => alike[i] == i && !empty.Contains(_areaCells[i])).ToList();
        var pieces = new SortedDictionary<byte, List<int>>();
        for (var i = 0; i < _masks.Length; i++)
        {
            if (_masks[i] is not { } mask || firsts.IndexOf(alike[i]) is not (>= 0 and var index)) continue;
            if (!pieces.TryGetValue(mask, out var list)) pieces[mask] = list = [];
            if (!list.Contains(index)) list.Add(index);
        }
        return new SetPictureImport(source, image, firsts.Select(i => _areaCells[i]).ToList(), pieces);
    }

    private DecodedImage? Decode()
    {
        if (SelectedSource is not { } source) return null;
        if (!_decoded.TryGetValue(source.Model.Id, out var image)) _decoded[source.Model.Id] = image = _decode(source.Model.Id);
        return image;
    }

    private void ClearArea()
    {
        _reader = null;
        _areaCells = [];
        _solid = null;
        _empty.Clear();
        _filled.Clear();
    }

    private void OnGridChanged()
    {
        ClearArea();
        Recognize();
    }

    partial void OnSelectedSourceChanged(SourceImageViewModel? value) => OnGridChanged();
    partial void OnOffsetLeftChanged(int value) => OnGridChanged();
    partial void OnOffsetTopChanged(int value) => OnGridChanged();
    partial void OnSpacingChanged(int value) => OnGridChanged();
    partial void OnModeChanged(SetPictureMode value) => Recognize();

    [RelayCommand]
    private void Browse()
    {
        if (_sourcePanel.BrowseForFile()) SelectedSource = Sources.LastOrDefault();
    }
}
