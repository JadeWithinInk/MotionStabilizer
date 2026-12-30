using MotionStabilizer.Adaptive;
using MotionStabilizer.Services;
using Xunit;

namespace MotionStabilizer.Tests;

public class AdaptiveRenderingTests
{
    [Fact]
    public void WorkerNotifiesOnFirstSampleOrMotionAfterIdle()
    {
        Assert.True(MotionFeed.NeedsWake(false, 0, 0, 0.066));
        Assert.False(MotionFeed.NeedsWake(true, 0, 0, 0.066));
        Assert.True(MotionFeed.NeedsWake(true, 0, 0.1, 0.066));
        Assert.False(MotionFeed.NeedsWake(true, 0.3, 0.7, 0.066));
        Assert.True(MotionFeed.NeedsWake(true, 0.3, 0.7, 0.18));
    }

    [Fact]
    public void CachedEdgeGradientsMatchEveryPixelAtAllWidths()
    {
        const int w = AdaptiveLayer.Width, h = AdaptiveLayer.Height;
        var pixels = new uint[w * h];
        for (int width = 5; width <= 25; width++)
        {
            AdaptiveLayer.BuildShade(pixels, width);
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var alpha = AdaptiveLayer.Edge((x + 0.5) / w, (y + 0.5) / h, width * 0.01);
                uint expected = (uint)Math.Round(255 * alpha) << 24;
                if (pixels[y * w + x] != expected)
                    Assert.Fail($"Mismatch at {x},{y}, width {width}");
            }
        }
    }

    [Theory]
    [InlineData(0.05)]
    [InlineData(0.10)]
    [InlineData(0.25)]
    public void ClearCenterAndBoundedCorners(double width)
    {
        for (int i = 0; i <= 100; i++)
        {
            double x = i / 100.0;
            Assert.Equal(1, AdaptiveLayer.Edge(x, 0, width));
            Assert.Equal(1, AdaptiveLayer.Edge(1, x, width));
            if (x >= width && x <= 1 - width)
                Assert.Equal(0, AdaptiveLayer.Edge(x, 0.5, width), 8);
            Assert.Equal(AdaptiveLayer.Edge(x, 0.5, width), AdaptiveLayer.Edge(0.5, 1 - x, width), 8);
        }
        Assert.Equal(0.5, AdaptiveLayer.Edge(width / 2, 0.5, width), 8);
    }

    [Fact]
    public void FadeIsBoundedAndDoesNotOvershoot()
    {
        double level = 0;
        for (int i = 0; i < 5; i++) level = AdaptiveController.Advance(level, 1.7, 0.03);
        Assert.Equal(1, level, 8);
        Assert.Equal(0.8, AdaptiveController.Advance(level, 0, 0.1), 8);
        for (int i = 0; i < 10; i++) level = AdaptiveController.Advance(level, 0, 0.05);
        Assert.Equal(0, level, 8);
        Assert.Equal(0.13, AdaptiveController.Advance(0, 0.13, 0.06), 8);
    }

    [Fact]
    public void OnlyFullscreenClientOnSelectedMonitorMatches()
    {
        var monitor = new Win32Interop.MonitorInfo(-2560, 0, 2560, 1440, 1.5);
        Assert.True(AdaptiveTarget.Covers(monitor, -2560, 0, 2560, 1440));
        Assert.False(AdaptiveTarget.Covers(monitor, 0, 0, 2560, 1440));
        Assert.False(AdaptiveTarget.Covers(monitor, -2560, 30, 2560, 1410));
        Assert.False(AdaptiveTarget.Covers(monitor, -2560, 0, 2560, 1392));
    }
}
