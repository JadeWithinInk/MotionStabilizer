using MotionStabilizer.Adaptive;
using Xunit;

namespace MotionStabilizer.Tests;

public class MotionEstimatorTests
{
    private const int W = MotionEstimator.Width, H = MotionEstimator.Height;
    private const double Interval = 1d / 15;

    private static byte[] Frame(int dx = 0, int dy = 0, double zoom = 1, double roll = 0)
    {
        var source = new byte[W * H];
        new Random(100).NextBytes(source);
        var result = new byte[W * H];
        for (int y = 0; y < H; y++)
        for (int x = 0; x < W; x++)
        {
            int sx = (int)Math.Round((x - W / 2) / zoom + (y - H / 2) * roll) + W / 2 + dx;
            int sy = (int)Math.Round((y - H / 2) / zoom - (x - W / 2) * roll) + H / 2 + dy;
            result[y * W + x] = source[(sy + H) % H * W + (sx + W) % W];
        }
        return result;
    }

    private static double Strength(byte[] next, double seconds = Interval)
    {
        var estimator = new MotionEstimator();
        Assert.Equal(0, estimator.Update(Frame(), 0));
        return estimator.Update(next, seconds);
    }

    [Fact]
    public void StaticSlowAndNoisyFramesRemainClear()
    {
        Assert.Equal(0, Strength(Frame()));
        Assert.Equal(0, Strength(Frame(1), 1d / 20));
        var noisy = Frame();
        var rng = new Random(13);
        for (int i = 0; i < noisy.Length; i++)
            noisy[i] = (byte)Math.Clamp(noisy[i] + rng.Next(-6, 7), 0, 255);
        Assert.Equal(0, Strength(noisy));
    }

    [Fact]
    public void SpeedIsNormalizedByElapsedTime()
    {
        double a = Strength(Frame(4), 1d / 15);
        double b = Strength(Frame(0, -3), 1d / 20);
        Assert.InRange(a, 0.25, 0.5);
        Assert.Equal(a, b, 5);
        Assert.InRange(Strength(Frame(-12, 8)), 0.9, 1);
    }

    [Theory]
    [InlineData(-16, -9)]
    [InlineData(16, 9)]
    [InlineData(16, -9)]
    [InlineData(-16, 9)]
    public void NoisyTranslationsAtSearchLimitsRetainFullResponse(int dx, int dy)
    {
        var moved = Frame(dx, dy);
        var random = new Random(90);
        for (int i = 0; i < moved.Length; i++)
            moved[i] = (byte)Math.Clamp(moved[i] + random.Next(-7, 8), 0, 255);
        Assert.Equal(1, Strength(moved));
    }

    [Fact]
    public void ReversalIncreasesResponseAndStoppingClearsIt()
    {
        var estimator = new MotionEstimator();
        estimator.Update(Frame(), Interval);
        double forward = estimator.Update(Frame(4), Interval);
        double reversed = estimator.Update(Frame(), Interval);
        Assert.InRange(reversed, forward + 0.1, 1);
        Assert.Equal(0, estimator.Update(Frame(), Interval));
    }

    [Fact]
    public void ForwardAndRotationalMotionSurviveOpposingLocalVectors()
    {
        Assert.InRange(Strength(Frame(zoom: 1.1)), 0.1, 1);
        Assert.InRange(Strength(Frame(roll: 0.11)), 0.1, 1);
    }

    [Fact]
    public void LocalAnimationAndExposureShiftDoNotTrigger()
    {
        var hud = Frame();
        Frame(8).AsSpan(0, W * 20).CopyTo(hud);
        Assert.Equal(0, Strength(hud));
        var brighter = Frame();
        for (int i = 0; i < brighter.Length; i++)
            brighter[i] = (byte)Math.Min(255, brighter[i] + 50);
        Assert.Equal(0, Strength(brighter));
    }

    [Fact]
    public void LargeUnmatchedMotionRequiresMoreThanOneCut()
    {
        var estimator = new MotionEstimator();
        estimator.Update(Frame(), Interval);
        Assert.Equal(0, estimator.Update(Frame(30), Interval));
        Assert.InRange(estimator.Update(Frame(60), Interval), 0.5, 1);
        Assert.Equal(0, estimator.Update(Frame(60), Interval));
        Assert.Equal(0, estimator.Update(Frame(), Interval));
    }

    [Fact]
    public void NewSessionBadTimestampOrMissingFrameCannotReuseOldMotion()
    {
        var estimator = new MotionEstimator();
        estimator.Update(Frame(), Interval);
        Assert.True(estimator.Update(Frame(4), Interval) > 0);
        estimator.Reset();
        Assert.Equal(0, estimator.Update(Frame(), Interval));
        Assert.Equal(0, estimator.Update(Frame(4), 0.6));
        Assert.Equal(0, estimator.Update(Frame(), double.NaN));
        Assert.Equal(0, estimator.Update(Frame(4), -1));
        Assert.Equal(0, estimator.Update(Array.Empty<byte>(), Interval));
        Assert.Equal(0, estimator.Update(Frame(), Interval));
    }
}
