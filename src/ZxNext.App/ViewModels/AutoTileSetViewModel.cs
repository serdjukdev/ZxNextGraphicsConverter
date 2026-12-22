using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using ZxNext.App.Rendering;
using ZxNext.Core.Conversion;
using ZxNext.Core.Model;
using ZxNext.Core.Project;

namespace ZxNext.App.ViewModels;

/// <summary>One entry of the Map Editor's Sets palette.</summary>
public sealed class AutoTileSetListItemViewModel(AutoTileSet set, ProjectState project, MapRenderCache? cache)
{
    public AutoTileSet Set { get; } = set;
    public string Name => Set.Name;
    public string CountLabel => $"{Set.Pieces.Count} of {AutoTiler.AllMasks.Count}";

    /// <summary>A 3x3 block of the set; null when it has no pieces.</summary>
    public BitmapSource? Preview { get; } = RenderBlock(set, project, cache);

    private static WriteableBitmap? RenderBlock(AutoTileSet set, ProjectState project, MapRenderCache? cache)
    {
        const int size = 3;
        var indices = new byte[size * size];
        var attributes = new byte[size * size];
        for (var i = 0; i < indices.Length; i++)
        {
            var mask = AutoTiler.MaskAt(i % size, i / size, (col, row) => col is >= 0 and < size && row is >= 0 and < size);
            if (AutoTiler.Resolve(set, mask) is not [var piece, ..] || project.Metatiles.FirstOrDefault(m => m.Id == piece.MetatileId) is not { } metatile) return null;
            indices[i] = (byte)metatile.SortIndex;
            attributes[i] = piece.Attribute;
        }
        var layer = new MapGridLayer { MetatileIndices = indices, CellAttributes = attributes };
        return TileGridBitmapRenderer.RenderMapGridLayer(layer, set.Kind, size, size, set.GridSize, project, cache);
    }
}

/// <summary>A metatile offered in the set window.</summary>
public partial class SetMetatileViewModel(Metatile metatile, BitmapSource preview, string? otherSet) : ObservableObject
{
    public Metatile Metatile { get; } = metatile;
    public string Name => Metatile.Name;
    public BitmapSource Preview { get; } = preview;
    public bool IsFree => otherSet is null;
    public string ToolTipText => otherSet is null ? Name : $"{Name}: already in set '{otherSet}'. A metatile can be in one set only.";

    /// <summary>Some slot of this set shows it.</summary>
    [ObservableProperty]
    private bool isUsed;
}

/// <summary>One picture of the picked slot.</summary>
public sealed record SetVariantViewModel(AutoTilePiece Piece, BitmapSource Preview, string Name);

/// <summary>
/// Backs the set window: which metatile goes to which of the 47 slots. Works on <see cref="Draft"/>,
/// the project changes only when the Map Editor saves it.
/// </summary>
public partial class AutoTileSetViewModel : ObservableObject
{
    public const int TryColumns = 14, TryRows = 5;

    private readonly ProjectState _project;
    private readonly MapRenderCache? _cache;
    private readonly Dictionary<AutoTilePiece, BitmapSource?> _pictures = [];
    private readonly Stack<AutoTileSet> _undo = new();
    private readonly MapAsset? _learnMap;
    private readonly CellRect? _learnArea;

    /// <summary>Slots in reading order of the sample drawing.</summary>
    private readonly List<byte> _slotOrder;

    public AutoTileSet Draft { get; private set; }
    public IReadOnlyList<SetMetatileViewModel> Metatiles { get; }

    public int SampleColumns => AutoTiler.SampleDrawing[0].Length;
    public int SampleRows => AutoTiler.SampleDrawing.Length;
    public bool[] SampleCells { get; }
    public bool[] TryCells { get; } = new bool[TryColumns * TryRows];

    /// <summary>Raised when the drawings have to be redrawn.</summary>
    public event Action? Changed;

    [ObservableProperty]
    private byte selectedMask;

    [ObservableProperty]
    private IReadOnlyList<SetVariantViewModel> variants = [];

    [ObservableProperty]
    private string messageText = "";

    public string SlotText => Describe(SelectedMask);
    public string CountText => $"{Draft.Pieces.Count} of {AutoTiler.AllMasks.Count} pieces set." +
        (Draft.Pieces.Count is var count && count > 0 && count < AutoTiler.AllMasks.Count ? " Missing ones use the most alike piece." : "");
    public bool CanLearn => _learnMap is not null && _learnArea is not null;
    public bool CanUndo => _undo.Count > 0;

    public bool MapEdgeFilled
    {
        get => Draft.MapEdgeFilled;
        set
        {
            if (Draft.MapEdgeFilled == value) return;
            Draft.MapEdgeFilled = value;
            OnPropertyChanged();
            Changed?.Invoke();
        }
    }

    /// <summary>In: the set to edit (a copy is made), and the map with its selected area to learn from, if any.</summary>
    public AutoTileSetViewModel(ProjectState project, AutoTileSet set, MapAsset? learnMap, CellRect? learnArea, MapRenderCache? cache = null)
    {
        _project = project;
        _cache = cache;
        _learnMap = learnMap;
        _learnArea = learnArea;
        Draft = set.Copy();
        SampleCells = AutoTiler.SampleDrawing.SelectMany(r => r.Select(c => c == '#')).ToArray();
        _slotOrder = Enumerable.Range(0, SampleCells.Length).Where(i => SampleCells[i]).Select(SampleMaskAt).Distinct().ToList();

        var others = project.AutoTileSets.Where(s => s.Id != set.Id && s.Kind == set.Kind && s.GridSize == set.GridSize)
            .SelectMany(s => s.Pieces.Values.SelectMany(p => p).Select(p => (p.MetatileId, s.Name)))
            .DistinctBy(p => p.MetatileId).ToDictionary(p => p.MetatileId, p => p.Name);
        Metatiles = project.Metatiles.Where(m => m.Kind == set.Kind && m.GridSize == set.GridSize && !m.IsReservedBlank).OrderBy(m => m.SortIndex)
            .Select(m => new SetMetatileViewModel(m, TileGridBitmapRenderer.RenderMetatile(m, project, cache), others.GetValueOrDefault(m.Id))).ToList();

        for (var row = 1; row < TryRows - 1; row++)
        {
            for (var col = 2; col < 8; col++) TryCells[row * TryColumns + col] = true;
        }
        selectedMask = _slotOrder.FirstOrDefault(m => !Draft.Pieces.ContainsKey(m), _slotOrder[0]);
        Refresh();
    }

    public byte SampleMaskAt(int cell) => AutoTiler.MaskAt(cell % SampleColumns, cell / SampleColumns,
        (col, row) => col >= 0 && row >= 0 && col < SampleColumns && row < SampleRows && SampleCells[row * SampleColumns + col]);

    public byte TryMaskAt(int cell) => AutoTiler.MaskAt(cell % TryColumns, cell / TryColumns,
        (col, row) => col >= 0 && row >= 0 && col < TryColumns && row < TryRows ? TryCells[row * TryColumns + col] : Draft.MapEdgeFilled);

    /// <summary>In: a slot and a cell number (which variant to show there). Out: its picture, null when the slot is empty.</summary>
    public BitmapSource? SlotPicture(byte mask, int cell) =>
        Draft.Pieces.TryGetValue(mask, out var pieces) && pieces.Count > 0 ? PictureOf(pieces[cell % pieces.Count]) : null;

    /// <summary>Same, but an empty slot shows the piece the map would get.</summary>
    public BitmapSource? MapPicture(byte mask, int cell) =>
        AutoTiler.Resolve(Draft, mask) is { Count: > 0 } pieces ? PictureOf(pieces[cell % pieces.Count]) : null;

    /// <summary>Puts a metatile into the picked slot: instead of what is there, or next to it as one more random variant. A slot that was empty hands over to the next empty one.</summary>
    public void Place(SetMetatileViewModel item, bool asVariant)
    {
        if (!item.IsFree) return;
        var piece = new AutoTilePiece(item.Metatile.Id);
        var wasEmpty = !Draft.Pieces.TryGetValue(SelectedMask, out var old);
        if (old is not null && (asVariant ? old.Contains(piece) : old is [var only] && only == piece)) return;

        PushUndo();
        Draft.Pieces[SelectedMask] = asVariant && old is not null ? [.. old, piece] : [piece];
        if (wasEmpty) SelectNextEmpty();
        Refresh();
    }

    public void Remove(SetVariantViewModel variant)
    {
        if (!Draft.Pieces.TryGetValue(SelectedMask, out var pieces) || !pieces.Contains(variant.Piece)) return;
        PushUndo();
        pieces.Remove(variant.Piece);
        if (pieces.Count == 0) Draft.Pieces.Remove(SelectedMask);
        Refresh();
    }

    public void ClearSlot()
    {
        if (!Draft.Pieces.ContainsKey(SelectedMask)) return;
        PushUndo();
        Draft.Pieces.Remove(SelectedMask);
        Refresh();
    }

    public void Undo()
    {
        if (!_undo.TryPop(out var previous)) return;
        previous.MapEdgeFilled = Draft.MapEdgeFilled;
        Draft = previous;
        Refresh();
    }

    public void SetTryCell(int cell, bool filled)
    {
        if (TryCells[cell] == filled) return;
        TryCells[cell] = filled;
        Changed?.Invoke();
    }

    /// <summary>Metatiles of the area selected on the map, to be asked which of them are filled. Second value: a guess (already in this set, or named after it).</summary>
    public List<(SetMetatileViewModel Item, bool Filled)> LearnCandidates()
    {
        if (_learnMap is not { } map || _learnArea is not { } area) return [];
        var layer = Draft.Kind == MetatileKind.FourBpp ? map.TilemapLayer : map.TileLayer8Bpp;
        var values = new HashSet<int>();
        for (var row = area.Row0; row <= area.Row1; row++)
        {
            for (var col = area.Col0; col <= area.Col1; col++) values.Add(layer.MetatileIndices[row * map.Width + col]);
        }
        return Metatiles.Where(m => m.IsFree && values.Contains(m.Metatile.SortIndex))
            .Select(m => (m, m.IsUsed || m.Name.StartsWith(Draft.Name, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    /// <summary>In: the filled metatiles of the area. Adds what the area shows to the slots.</summary>
    public void Learn(IReadOnlyCollection<Metatile> filled)
    {
        if (_learnMap is not { } map || _learnArea is not { } area || filled.Count == 0) return;
        PushUndo();
        var before = Draft.Pieces.Count;
        var added = AutoTiler.Learn(_project, Draft, map, area.Col0, area.Row0, area.Width, area.Height, filled.Select(m => m.Id).ToHashSet());
        if (added == 0) _undo.Pop();
        SelectNextEmpty();
        Refresh();
        var several = Draft.Pieces.Values.Count(p => p.Count > 1);
        MessageText = added == 0
            ? "Nothing new in the selected area."
            : $"Learned {added} picture(s), {Draft.Pieces.Count - before} new slot(s)." +
              (several > 0 ? $" {several} slot(s) have more than one picture: they are used at random, remove the wrong ones." : "");
    }

    private void SelectNextEmpty()
    {
        var start = _slotOrder.IndexOf(SelectedMask) + 1;
        var next = _slotOrder.Skip(start).Concat(_slotOrder.Take(start)).Where(m => !Draft.Pieces.ContainsKey(m)).Take(1).ToList();
        if (next.Count > 0) SelectedMask = next[0];
    }

    private void PushUndo()
    {
        _undo.Push(Draft.Copy());
        MessageText = "";
    }

    private void Refresh()
    {
        RefreshVariants();
        var used = Draft.Pieces.Values.SelectMany(p => p).Select(p => p.MetatileId).ToHashSet();
        foreach (var item in Metatiles) item.IsUsed = used.Contains(item.Metatile.Id);
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(CanUndo));
        Changed?.Invoke();
    }

    private void RefreshVariants() => Variants = Draft.Pieces.TryGetValue(SelectedMask, out var pieces)
        ? pieces.Where(p => PictureOf(p) is not null)
            .Select(p => new SetVariantViewModel(p, PictureOf(p)!, _project.Metatiles.First(m => m.Id == p.MetatileId).Name)).ToList()
        : [];

    partial void OnSelectedMaskChanged(byte value)
    {
        OnPropertyChanged(nameof(SlotText));
        RefreshVariants();
        Changed?.Invoke();
    }

    private BitmapSource? PictureOf(AutoTilePiece piece)
    {
        if (_pictures.TryGetValue(piece, out var picture)) return picture;
        var metatile = _project.Metatiles.FirstOrDefault(m => m.Id == piece.MetatileId);
        if (metatile is not null && piece.Attribute != 0 && _project.Assets.FirstOrDefault(a => a.Id == metatile.Cells[0].TileAssetId) is { } tile)
        {
            var (mirrorX, mirrorY, rotate, slot) = CellAttributePacking.Unpack(piece.Attribute);
            picture = TileGridBitmapRenderer.RenderTile(tile, _project, mirrorX, mirrorY, rotate, slot, _cache);
        }
        else if (metatile is not null)
        {
            picture = TileGridBitmapRenderer.RenderMetatile(metatile, _project, _cache);
        }
        return _pictures[piece] = picture;
    }

    private static string Describe(byte mask)
    {
        (byte Bit, string Name)[] sides = [(AutoTiler.Up, "up"), (AutoTiler.Right, "right"), (AutoTiler.Down, "down"), (AutoTiler.Left, "left")];
        (byte Bit, byte Sides, string Name)[] corners =
        [
            (AutoTiler.UpLeft, AutoTiler.Up | AutoTiler.Left, "top left"), (AutoTiler.UpRight, AutoTiler.Up | AutoTiler.Right, "top right"),
            (AutoTiler.DownLeft, AutoTiler.Down | AutoTiler.Left, "bottom left"), (AutoTiler.DownRight, AutoTiler.Down | AutoTiler.Right, "bottom right")
        ];
        var joined = sides.Where(s => (mask & s.Bit) != 0).Select(s => s.Name).ToList();
        var inner = corners.Where(c => (mask & c.Sides) == c.Sides && (mask & c.Bit) == 0).Select(c => c.Name).ToList();
        var text = joined.Count == 0 ? "Stands alone" : joined.Count == 4 ? "Joined on all sides" : $"Joined: {string.Join(", ", joined)}";
        return inner.Count == 0 ? text : $"{text}. Inner corner: {string.Join(", ", inner)}";
    }
}
