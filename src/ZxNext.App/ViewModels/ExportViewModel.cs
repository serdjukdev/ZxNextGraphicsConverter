using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using ZxNext.Core.Export;
using ZxNext.Core.Project;
using ZxNext.Core.Settings;

namespace ZxNext.App.ViewModels;

/// <summary>
/// One row in the Export dialog's preview grid — a folder (most categories) or one Layer2 image
/// (a Layer2 folder can hold several independent full-screen images, each needing its own chunk
/// size choice; see <see cref="ExportService.ExportAll"/>'s remarks on <c>RowKey</c>).
/// DataBytes is the .bin/.til/.spr/.l2 chunk(s) only — every row ALSO gets a separate .pal file,
/// but that's always exactly <see cref="PaletteFileWriter.FileSizeBytes"/> (512) regardless of
/// category or chunk size, so it isn't worth its own per-row column (see the static note in
/// ExportWindow.xaml instead) — showing it per row used to read as if it varied, or worse, as if
/// it were being added into the data size shown here.
/// Changing <see cref="SelectedChunkSize"/> re-runs the real packing logic (via the recompute
/// callback passed at construction) so ChunkCount/DataBytes always reflect what will ACTUALLY be
/// written, not just an estimate — chunk count/padding genuinely depends on chunk size, not just
/// simple division.
/// </summary>
public partial class ExportFolderRowViewModel : ObservableObject
{
    private readonly Func<string, ExportChunkSize, (int ChunkCount, int DataBytes)> _recompute;

    public string RowKey { get; }
    public string FolderPath { get; }
    public int AssetCount { get; }

    /// <summary>Left accent-bar colour for this row, matching the project tree's category-type tints
    /// (4bpp green / 8bpp blue / Layer2 violet); a map's grid/metatile/object rows get the neutral tint.
    /// Derived from <see cref="FolderPath"/> ("sprite/8bpp/walk", "layer2/256x192/images", "map/level1").</summary>
    public System.Windows.Media.Brush RowAccent =>
        FolderPath.StartsWith("layer2/", StringComparison.Ordinal) ? UiPalette.Layer2Accent
        : FolderPath.StartsWith("map/", StringComparison.Ordinal) ? UiPalette.NeutralAccent
        : FolderPath.Contains("8bpp", StringComparison.Ordinal) ? UiPalette.EightBppAccent
        : UiPalette.FourBppAccent;

    /// <summary>Soft selection fill for this row, matching the same tints.</summary>
    public System.Windows.Media.Brush RowSelectionFill =>
        FolderPath.StartsWith("layer2/", StringComparison.Ordinal) ? UiPalette.Layer2Selection
        : FolderPath.StartsWith("map/", StringComparison.Ordinal) ? UiPalette.NeutralSelection
        : FolderPath.Contains("8bpp", StringComparison.Ordinal) ? UiPalette.EightBppSelection
        : UiPalette.FourBppSelection;

    /// <summary>Displayed instead of AssetCount/ChunkCount/DataBytes when !IsChunkConfigurable — those are always 0 for the asm-embedded rows (no Placements/Chunks at all), and showing a bare "0" reads as "empty/broken" rather than "not applicable to this row kind."</summary>
    public string AssetCountDisplay => IsChunkConfigurable ? AssetCount.ToString() : "—";

    /// <summary>False for the asm-embedded map/metatile/object rows (2026-08-23 export-format redesign) — their data is written as inline `db` bytes in the .asm text, never packed into separate chunk files, so a chunk-size choice is meaningless for them. The View hides the Chunk-size combo when this is false.</summary>
    public bool IsChunkConfigurable { get; }

    /// <summary>True only for a Tile8Bpp row — see <see cref="PixelExportOrder"/> for why this choice exists and why it's specific to that one category. Doesn't affect ChunkCount/DataBytes (same total bytes either way), so unlike SelectedChunkSize this never triggers a recompute.</summary>
    public bool IsPixelOrderConfigurable { get; }

    [ObservableProperty]
    private ExportChunkSize selectedChunkSize;

    [ObservableProperty]
    private PixelExportOrder selectedPixelOrder;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChunkCountDisplay))]
    private int chunkCount;

    public string ChunkCountDisplay => IsChunkConfigurable ? ChunkCount.ToString() : "—";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DataBytesDisplay))]
    private int dataBytes;

    public string DataBytesDisplay => IsChunkConfigurable ? DataBytes.ToString() : "—";

    /// <summary>Whether this row actually gets written when "Export" is clicked — checked by default. <see cref="ExportViewModel.CanExport"/> requires at least one row to still be checked.</summary>
    [ObservableProperty]
    private bool isIncluded = true;

    public ExportFolderRowViewModel(string rowKey, string folderPath, int assetCount, int chunkCount, int dataBytes, bool isChunkConfigurable, bool isPixelOrderConfigurable,
        Func<string, ExportChunkSize, (int ChunkCount, int DataBytes)> recompute, AppSettings settings)
    {
        RowKey = rowKey;
        FolderPath = folderPath;
        AssetCount = assetCount;
        this.chunkCount = chunkCount;
        this.dataBytes = dataBytes;
        IsChunkConfigurable = isChunkConfigurable;
        IsPixelOrderConfigurable = isPixelOrderConfigurable;
        selectedChunkSize = settings.DefaultExportChunkSize ?? ExportChunkSize.EightKb;
        // Only Tile8Bpp rows expose the choice; leaving a fixed-row-major row's field at the settings
        // default would be invisible but confusing if this VM is ever read for a non-configurable row.
        selectedPixelOrder = isPixelOrderConfigurable
            ? settings.DefaultPixelExportOrder ?? PixelExportOrder.RowMajor
            : PixelExportOrder.RowMajor;
        _recompute = recompute;
    }

    partial void OnSelectedChunkSizeChanged(ExportChunkSize value)
    {
        (ChunkCount, DataBytes) = _recompute(RowKey, value);
    }
}

/// <summary>One selectable entry in the chunk-size ComboBox — pairs the real enum value with a human label ("8 KB" rather than the raw "EightKb"), bound via DisplayMemberPath/SelectedValuePath so no IValueConverter is needed.</summary>
public sealed record ChunkSizeOption(ExportChunkSize Value, string Label);

/// <summary>One selectable entry in the Tile8Bpp-only pixel-order ComboBox — see <see cref="PixelExportOrder"/>.</summary>
public sealed record PixelOrderOption(PixelExportOrder Value, string Label);

/// <summary>Backs the Export dialog: a read-only-except-for-chunk-size preview of what will be written (per-row chunk/byte counts, each with its own 8KB/16KB/whole-file choice) plus the chosen output directory.</summary>
public partial class ExportViewModel : ObservableObject
{
    public static IReadOnlyList<ChunkSizeOption> AvailableChunkSizes { get; } =
    [
        new(ExportChunkSize.EightKb, "8 KB"),
        new(ExportChunkSize.SixteenKb, "16 KB"),
        new(ExportChunkSize.WholeFile, "Whole file")
    ];

    public static IReadOnlyList<PixelOrderOption> AvailablePixelOrders { get; } =
    [
        new(PixelExportOrder.RowMajor, "Row-major"),
        new(PixelExportOrder.ColumnMajor, "Column-major")
    ];

    public ObservableCollection<ExportFolderRowViewModel> Folders { get; } = [];

    /// <summary>
    /// Every placed object, across every map, with no type assigned — shown as a prominent red banner
    /// above the row grid so a forgotten "Set Type..." doesn't silently slip into an export. Non-blocking:
    /// an untyped object exports fine (type byte 0xFF, same as any deliberately untyped object), this is
    /// purely a heads-up to catch a mistake before it's too late to notice. One line per object, e.g.
    /// "Level1: Enemy at (32, 64)".
    /// </summary>
    public ObservableCollection<string> UntypedObjectWarnings { get; } = [];

    public bool HasUntypedObjectWarnings => UntypedObjectWarnings.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport))]
    private string outputDirectory = ""; // set by the caller from the project's own export folder

    /// <summary>Requires at least one row still checked (<see cref="ExportFolderRowViewModel.IsIncluded"/>) in addition to the existing output-directory requirement — unchecking every row leaves nothing to write.</summary>
    public bool CanExport => !string.IsNullOrWhiteSpace(OutputDirectory) && Folders.Any(f => f.IsIncluded);

    public ExportViewModel(IReadOnlyList<FolderExportResult> results, Func<string, ExportChunkSize, (int ChunkCount, int DataBytes)> recompute,
        IReadOnlyList<ReferenceIntegrityService.UntypedObject>? untypedObjects = null)
    {
        foreach (var o in untypedObjects ?? [])
            UntypedObjectWarnings.Add($"{o.MapName}: {o.SpriteName} at ({o.X}, {o.Y})");

        var settings = AppSettingsStore.Load(); // one read for all rows
        foreach (var r in results)
        {
            var row = new ExportFolderRowViewModel(
                r.RowKey,
                r.FolderPath,
                r.Placements.Count,
                r.Chunks.Count,
                r.Chunks.Sum(c => c.Data.Length),
                r.IsChunked,
                r.IsPixelOrderConfigurable,
                recompute, settings);
            row.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ExportFolderRowViewModel.IsIncluded)) OnPropertyChanged(nameof(CanExport));
            };
            Folders.Add(row);
        }
    }

    /// <summary>The chunk size the user picked for a given row — falls back to 8KB (the default) for any row not found, which should never actually happen since every row's key comes from the same results this view model was built from.</summary>
    public ExportChunkSize ChunkSizeForRow(string rowKey) =>
        Folders.FirstOrDefault(f => f.RowKey == rowKey)?.SelectedChunkSize ?? ExportChunkSize.EightKb;

    /// <summary>The pixel order the user picked for a given row (only meaningful for Tile8Bpp rows) — falls back to RowMajor.</summary>
    public PixelExportOrder PixelOrderForRow(string rowKey) =>
        Folders.FirstOrDefault(f => f.RowKey == rowKey)?.SelectedPixelOrder ?? PixelExportOrder.RowMajor;

    /// <summary>Only the rows the user left checked — what actually gets written when "Export" is clicked.</summary>
    public IReadOnlyList<string> IncludedRowKeys => Folders.Where(f => f.IsIncluded).Select(f => f.RowKey).ToList();
}
