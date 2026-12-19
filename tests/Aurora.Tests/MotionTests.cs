using Aurora.Motion;
using Xunit;

namespace AdofaiModManager.Tests;

public class MotionTests
{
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
