using ZxNext.Core.Quantization;

namespace ZxNext.Core.AtlasSlicer;

/// <summary>
/// What the slicer dialog works out once instead of on every click: the colour key of each cell of the
/// picture, and the keys of tiles and metatiles the project already has (they cost nothing).
/// </summary>
public sealed class AtlasSliceCache(IReadOnlyCollection<string>? existingTiles = null, IReadOnlyCollection<string>? existingMetatiles = null)
{
    private readonly Dictionary<PixelRect, string?> _keys = [];

    public IReadOnlyCollection<string> ExistingTiles { get; } = existingTiles ?? [];
    public IReadOnlyCollection<string> ExistingMetatiles { get; } = existingMetatiles ?? [];

    /// <summary>Forget the cell keys: the grid changed.</summary>
    public void ClearKeys() => _keys.Clear();

    /// <summary>Out: the cell's <see cref="CellSignature"/> key, null when it is fully transparent. The picture and settings must not change between calls.</summary>
    public string? KeyOf(byte[] rgba, int width, int height, PixelRect rect, CellSignatureSettings settings)
    {
        if (_keys.TryGetValue(rect, out var key)) return key;

        var cell = PixelRectExtractor.ExtractPadded(rgba, width, height, rect);
        key = IsFullyTransparent(cell) ? null : CellSignature.Of(cell, rect.Width, rect.Height, settings);
        _keys[rect] = key;
        return key;
    }

    /// <summary>In: keys of a metatile's cells in order, null = transparent. Out: key of the whole metatile.</summary>
    public static string MetatileKey(IEnumerable<string?> cellKeys) => string.Join('|', cellKeys.Select(k => k ?? "BLANK"));

    /// <summary>Same alpha&lt;128 threshold as <c>TransparentTileDetector</c>/<c>AssetImporter</c>.</summary>
    private static bool IsFullyTransparent(byte[] cellRgba)
    {
        for (var i = 3; i < cellRgba.Length; i += 4)
        {
            if (cellRgba[i] >= 128) return false;
        }
        return true;
    }
}
