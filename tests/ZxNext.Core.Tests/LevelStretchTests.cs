using ZxNext.Core.Quantization;

namespace ZxNext.Core.Tests;

public class LevelStretchTests
{
    private static byte[] Pixels(params (byte R, byte G, byte B, byte A)[] px) =>
        px.SelectMany(p => new[] { p.R, p.G, p.B, p.A }).ToArray();

    [Fact]
    public void Off_ReturnsInputUnchanged()
    {
        var rgba = Pixels((10, 20, 30, 255));
        var stretch = LevelStretch.Measure(rgba, StretchMode.Off);
        Assert.Same(rgba, stretch.Apply(rgba));
    }

    [Fact]
    public void Together_UsesOneRangeForAllChannels()
    {
        var rgba = Pixels((0, 50, 100, 255), (100, 100, 100, 255));
        var result = LevelStretch.Measure(rgba, StretchMode.Together).Apply(rgba);
        Assert.Equal(new byte[] { 0, 128, 255, 255, 255, 255, 255, 255 }, result);
    }

    [Fact]
    public void PerChannel_StretchesEachChannelSeparately()
    {
        var rgba = Pixels((0, 50, 100, 255), (100, 100, 150, 255));
        var result = LevelStretch.Measure(rgba, StretchMode.PerChannel).Apply(rgba);
        Assert.Equal(new byte[] { 0, 0, 0, 255, 255, 255, 255, 255 }, result);
    }

    [Fact]
    public void TransparentPixels_AreIgnoredWhenMeasuring()
    {
        var rgba = Pixels((50, 50, 50, 255), (100, 100, 100, 255), (255, 255, 255, 0));
        var stretch = LevelStretch.Measure(rgba, StretchMode.Together);
        Assert.Equal(50, stretch.RMin);
        Assert.Equal(100, stretch.RMax);
    }

    [Fact]
    public void FlatChannel_StaysAsIs()
    {
        var rgba = Pixels((40, 0, 7, 255), (40, 200, 7, 255));
        var result = LevelStretch.Measure(rgba, StretchMode.PerChannel).Apply(rgba);
        Assert.Equal(40, result[0]);
        Assert.Equal(7, result[2]);
    }
}
