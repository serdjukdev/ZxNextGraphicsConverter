namespace ZxNext.Core.Conversion;

/// <summary>What the Metatile Editor can do to a whole picture.</summary>
public enum PictureTurn
{
    RotateClockwise,
    MirrorHorizontally,
    MirrorVertically
}

/// <summary>Orientation of a square picture as the three hardware bits: 1 = mirror X, 2 = mirror Y, 4 = rotate.</summary>
public static class TileTurn
{
    public static int Of(bool mirrorX, bool mirrorY, bool rotate) => (mirrorX ? 1 : 0) | (mirrorY ? 2 : 0) | (rotate ? 4 : 0);

    /// <summary>In: a point of the picture drawn with these bits. Out: the point of the tile shown there. Hardware order: rotate flips the meaning of mirror X.</summary>
    public static (int X, int Y) SourceOf(int bits, int x, int y, int size)
    {
        var rotate = (bits & 4) != 0;
        var sourceX = (bits & 1) != 0 ^ rotate ? size - 1 - x : x;
        var sourceY = (bits & 2) != 0 ? size - 1 - y : y;
        return rotate ? (sourceY, sourceX) : (sourceX, sourceY);
    }

    /// <summary>In: a point of the turned picture. Out: the point of the picture before the turn.</summary>
    public static (int X, int Y) SourceOf(PictureTurn turn, int x, int y, int size) => turn switch
    {
        PictureTurn.RotateClockwise => (y, size - 1 - x),
        PictureTurn.MirrorHorizontally => (size - 1 - x, y),
        _ => (x, size - 1 - y)
    };

    /// <summary>In: the bits a tile is drawn with, a turn of what is seen. Out: the bits that show the turned picture.</summary>
    public static int Then(int bits, PictureTurn turn) =>
        Enumerable.Range(0, 8).First(candidate => new[] { (0, 0), (1, 0), (0, 1) }.All(p =>
        {
            var before = SourceOf(turn, p.Item1, p.Item2, 8);
            return SourceOf(candidate, p.Item1, p.Item2, 8) == SourceOf(bits, before.X, before.Y, 8);
        }));

    /// <summary>In: pixels of a square picture, bytes per pixel, bits. Out: the pixels as drawn with these bits (the same array when there are none).</summary>
    public static byte[] Apply(byte[] pixels, int bytesPerPixel, int bits)
    {
        if (bits == 0) return pixels;
        var size = (int)Math.Sqrt(pixels.Length / bytesPerPixel);
        var result = new byte[pixels.Length];
        for (var i = 0; i < size * size; i++)
        {
            var (x, y) = SourceOf(bits, i % size, i / size, size);
            Array.Copy(pixels, (y * size + x) * bytesPerPixel, result, i * bytesPerPixel, bytesPerPixel);
        }
        return result;
    }
}
