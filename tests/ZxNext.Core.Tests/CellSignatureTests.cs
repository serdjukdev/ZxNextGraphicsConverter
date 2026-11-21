using ZxNext.Core.AtlasSlicer;
using ZxNext.Core.Quantization;

namespace ZxNext.Core.Tests;

public class CellSignatureTests
{
    private static byte[] Solid(int w, int h, byte r, byte g, byte b, byte a = 255) =>
        Enumerable.Range(0, w * h).SelectMany(_ => new[] { r, g, b, a }).ToArray();

    [Fact]
    public void NearBlackShades_GiveTheSameKey()
    {
        Assert.Equal(CellSignature.Of(Solid(8, 8, 0, 0, 0), 8, 8, default),
                     CellSignature.Of(Solid(8, 8, 3, 1, 4), 8, 8, default));
    }

    [Fact]
    public void DifferentNextColours_GiveDifferentKeys()
    {
        Assert.NotEqual(CellSignature.Of(Solid(8, 8, 0, 0, 0), 8, 8, default),
                        CellSignature.Of(Solid(8, 8, 255, 0, 0), 8, 8, default));
    }

    [Fact]
    public void TransparentPixels_IgnoreTheirRgb()
    {
        Assert.Equal(CellSignature.Of(Solid(8, 8, 0, 0, 0, 0), 8, 8, default),
                     CellSignature.Of(Solid(8, 8, 200, 10, 90, 0), 8, 8, default));
    }

    [Fact]
    public void Planner_CountsNearBlackTilesAsOneTile()
    {
        // One 2x2 block (16x16): left column red, right column two slightly different near-blacks.
        const int width = 16;
        var rgba = new byte[width * 16 * 4];
        for (var y = 0; y < 16; y++)
        for (var x = 0; x < 16; x++)
        {
            var o = (y * width + x) * 4;
            var (r, g, b) = x < 8 ? ((byte)255, (byte)0, (byte)0) : y < 8 ? ((byte)0, (byte)0, (byte)0) : ((byte)2, (byte)3, (byte)1);
            rgba[o] = r; rgba[o + 1] = g; rgba[o + 2] = b; rgba[o + 3] = 255;
        }

        var (tiles, metatiles) = AtlasCapacityPlanner.ComputeMetatileBlockUsage(
            rgba, width, [new PixelRect(0, 0, 16, 16)], gridSize: 2, skipDuplicateCells: true, includedUnits: [true]);

        Assert.Equal(2, tiles); // red + one black
        Assert.Equal(1, metatiles);
    }
}
