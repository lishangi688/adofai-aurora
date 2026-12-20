using Aurora.Motion;
using Xunit;

namespace AdofaiModManager.Tests;

public class MotionTests
{
    [Theory]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(179)]
    [InlineData(240)]
    public void WheelBurstsSettleWithoutOvershoot(int hz)
    {
        var motion = new ScrollMotion(0);
        for (var frame = 0; frame < hz; frame++)
        {
            var target = 90 * Math.Min(14, 1 + frame * 40 / hz);
            var before = motion.Position;
            Assert.InRange(motion.Advance(target, 1.0 / hz), before, target);
        }
        Assert.InRange(motion.Position, 1259.5, 1260);
    }

    [Fact]
    public void WheelLimitsCatchUpAndReversesImmediately()
    {
        var motion = new ScrollMotion(0);
        for (var i = 0; i < 8; i++) motion.Advance(300, 1.0 / 180);
        var before = motion.Position;
        Assert.InRange(motion.Advance(300, .25) - before, 0.1, 25);
        var close = motion.Position + 1;
        Assert.InRange(motion.Advance(close, .01), close - 1, close);
        var turning = motion.Position;
        Assert.True(motion.Advance(0, .01) < turning);
        Assert.Equal(motion.Position, motion.Advance(0, 0));
    }

    [Fact]
    public void ElapsedTimeDeterminesPositionAcrossFrameRates()
    {
        var start = new Spring(15, -200);
        var split = start.Advance(244, .016).Advance(244, .045);
        var single = start.Advance(244, .061);
        Assert.Equal(single.Position, split.Position, 8);
        Assert.Equal(single.Velocity, split.Velocity, 8);
    }

    [Fact]
    public void ReverseKeepsVelocityThenSettles()
    {
        var moving = new Spring(0, 0).Advance(240, .04);
        Assert.True(moving.Velocity > 0);
        Assert.Equal(moving, moving.Advance(0, 0));
        Assert.True(moving.Advance(0, .001).Position > moving.Position);
        Assert.InRange(moving.Advance(0, .4).Position, 0, .1);
    }
}
