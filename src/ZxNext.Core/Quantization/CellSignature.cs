namespace ZxNext.Core.Quantization;

/// <summary>Dither mode and stretch a slice will be imported with; default = None / Off.</summary>
public readonly record struct CellSignatureSettings(DitherMode Dither, LevelStretch Stretch);

/// <summary>
/// Duplicate key of one cell AFTER conversion to Next colours: two cells that look different in the
/// source but become the same on the Next (e.g. near-black shades) get the same key. Uses the exact
/// conversion AssetImporter.Import runs on that cell, so the slicer dialog and the import agree.
/// </summary>
public static class CellSignature
{
    /// <summary>In: cell RGBA32, its size, the import settings. Out: key; a transparent pixel is one fixed value whatever its RGB.</summary>
    public static string Of(byte[] cellRgba, int width, int height, CellSignatureSettings settings)
    {
        var matched = NextDitherer.Apply(settings.Stretch.Apply(cellRgba), width, height, settings.Dither);
        var key = new byte[matched.Length * 2];
        for (var i = 0; i < matched.Length; i++)
        {
            var value = cellRgba[i * 4 + 3] < 128 ? 0xFFFF : matched[i].ToNineBitValue();
            key[i * 2] = (byte)value;
            key[i * 2 + 1] = (byte)(value >> 8);
        }
        return Convert.ToBase64String(key);
    }
}
