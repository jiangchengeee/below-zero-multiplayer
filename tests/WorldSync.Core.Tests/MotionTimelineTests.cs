using BelowZeroMultiplayer.WorldSync.Core;
using Xunit;

public sealed class MotionTimelineTests
{
    [Fact]
    public void StableStreamUsesShortDelayAndRecoversAfterJitter()
    {
        var stream = new MotionTimeline();
        double now = 0, last = -1;
        for (int i = 0; i < 240; i++)
        {
            now += i >= 80 && i < 160 ? (i % 2 == 0 ? 0.092 : 0.002) : 0.033;
            stream.Observe(now);
            Assert.InRange(stream.Delay, 0.035, 0.105);
            double at = stream.RenderAt(now);
            Assert.True(at >= last);
            last = at;
            if (i == 79 || i == 239) Assert.InRange(stream.Delay, 0.035, 0.041);
            if (i == 159) Assert.True(stream.Delay > 0.090);
        }
    }

    [Fact]
    public void IgnoresOldSamplesAndResetsAfterIdle()
    {
        var stream = new MotionTimeline();
        stream.Observe(1);
        stream.Observe(1.1);
        double delay = stream.Delay;
        stream.Observe(1);
        Assert.Equal(delay, stream.Delay);
        stream.Observe(3);
        Assert.Equal(0.060, stream.Delay);
        Assert.Equal(stream.RenderAt(3), stream.RenderAt(3));
    }
}
