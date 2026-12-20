using AdofaiModManager.Views;
using Xunit;

namespace AdofaiModManager.Tests;

public class WindowLayoutTests
{
    [Theory]
    [InlineData(1200, 780, 1)]
    [InlineData(920, 620, 1)]
    [InlineData(960, 516, 516d / 620)]
    [InlineData(828, 620, 0.9)]
    [InlineData(768, 416, 416d / 620)]
    [InlineData(0, 0, 1)]
    public void FitOnlyWhenWorkAreaIsSmall(double width, double height, double expected)
    {
        Assert.Equal(expected, WindowLayout.Scale(width, height), 8);
    }
}
