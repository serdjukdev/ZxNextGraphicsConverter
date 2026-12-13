using ZxNext.Core.Export;
using Xunit;

namespace ZxNext.Core.Tests;

public class AtlasLayoutTests
{
    [Theory]
    [InlineData(1, 16, 16, 1, 1, 16, 16)]
    [InlineData(10, 8, 8, 4, 3, 32, 32)]
    [InlineData(64, 8, 8, 8, 8, 64, 64)]
    [InlineData(100, 16, 16, 16, 7, 256, 128)]
    [InlineData(3, 8, 8, 2, 2, 16, 16)]
    public void PicksSmallestPowerOfTwoPicture(int count, int cellW, int cellH, int cols, int rows, int width, int height)
    {
        var layout = AtlasLayout.Compute(count, cellW, cellH);

        Assert.Equal(new AtlasLayout(cols, rows, width, height), layout);
        Assert.True(layout.Columns * layout.Rows >= count);
        Assert.True(layout.Columns * cellW <= layout.Width && layout.Rows * cellH <= layout.Height);
    }

    [Fact]
    public void NoCells_GivesEmptyLayout() => Assert.Equal(0, AtlasLayout.Compute(0, 8, 8).Width);
}
