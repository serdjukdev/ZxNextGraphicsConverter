namespace ZxNext.Core.Quantization;

/// <summary>
/// Brightness range of one whole source image, and the stretch of that range to 0..255.
/// Measured over the WHOLE source, never per tile, so every tile cut from it stretches the same way
/// (no seams). <c>default</c> is Off: <see cref="Apply"/> returns its input untouched.
/// </summary>
public readonly record struct LevelStretch(StretchMode Mode, byte RMin, byte RMax, byte GMin, byte GMax, byte BMin, byte BMax)
{
    /// <summary>In: full source RGBA32, mode. Out: the range of its opaque pixels (alpha 128+, the importer's rule).</summary>
    public static LevelStretch Measure(byte[] rgba32, StretchMode mode)
    {
        if (mode == StretchMode.Off) return default;

        int rMin = 255, gMin = 255, bMin = 255, rMax = 0, gMax = 0, bMax = 0;
        for (var o = 0; o + 3 < rgba32.Length; o += 4)
        {
            if (rgba32[o + 3] < 128) continue;
            int r = rgba32[o], g = rgba32[o + 1], b = rgba32[o + 2];
            if (r < rMin) rMin = r;
            if (r > rMax) rMax = r;
            if (g < gMin) gMin = g;
            if (g > gMax) gMax = g;
            if (b < bMin) bMin = b;
            if (b > bMax) bMax = b;
        }

        if (rMin > rMax) return default; // no opaque pixel at all

        if (mode == StretchMode.Together)
        {
            var lo = Math.Min(rMin, Math.Min(gMin, bMin));
            var hi = Math.Max(rMax, Math.Max(gMax, bMax));
            rMin = gMin = bMin = lo;
            rMax = gMax = bMax = hi;
        }

        return new LevelStretch(mode, (byte)rMin, (byte)rMax, (byte)gMin, (byte)gMax, (byte)bMin, (byte)bMax);
    }

    /// <summary>In: RGBA32 (the measured image or a cell of it). Out: a stretched copy, alpha untouched; Off returns the input itself.</summary>
    public byte[] Apply(byte[] rgba32)
    {
        if (Mode == StretchMode.Off) return rgba32;

        var r = Lut(RMin, RMax);
        var g = Lut(GMin, GMax);
        var b = Lut(BMin, BMax);
        var result = (byte[])rgba32.Clone();
        for (var o = 0; o + 3 < result.Length; o += 4)
        {
            result[o] = r[result[o]];
            result[o + 1] = g[result[o + 1]];
            result[o + 2] = b[result[o + 2]];
        }
        return result;
    }

    /// <summary>min..max onto 0..255; a flat channel (max not above min) stays as is.</summary>
    private static byte[] Lut(byte min, byte max)
    {
        var lut = new byte[256];
        for (var v = 0; v < 256; v++)
        {
            lut[v] = max <= min
                ? (byte)v
                : (byte)Math.Clamp((int)Math.Round((v - min) * 255.0 / (max - min)), 0, 255);
        }
        return lut;
    }
}
