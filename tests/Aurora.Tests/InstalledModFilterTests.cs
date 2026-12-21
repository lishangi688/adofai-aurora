using AdofaiModManager.Models;
using AdofaiModManager.Views;
using Xunit;

namespace AdofaiModManager.Tests;

public sealed class InstalledModFilterTests
{
    private static readonly InstalledMod Practice = new()
    {
        Id = "OrbitPractice",
        DisplayName = "轨道练习",
        Author = "Aurora Test",
        IsEnabled = false,
        HasUpdate = true
    };

    [Theory]
    [InlineData("", true)]
    [InlineData("练习", true)]
    [InlineData("orbit", true)]
    [InlineData("PRACTICE", true)]
    [InlineData("TEST", true)]
    [InlineData("其它", false)]
    public void SearchUsesNameIdOrAuthor(string query, bool match)
        => Assert.Equal(match, InstalledModFilter.Matches(Practice, query, InstalledState.All));

    [Fact]
    public void StateAndTextAreCombinedEvenIfDisabledModHasAnUpdate()
    {
        Assert.False(InstalledModFilter.Matches(Practice, "轨道", InstalledState.Enabled));
        Assert.True(InstalledModFilter.Matches(Practice, "轨道", InstalledState.Disabled));
        Assert.True(InstalledModFilter.Matches(Practice, "orbit", InstalledState.Updatable));
        Assert.False(InstalledModFilter.Matches(Practice, "other", InstalledState.Updatable));
    }

    [Fact]
    public void MissingAuthorDoesNotPreventFiltering()
    {
        var mod = new InstalledMod { Id = "bare", IsEnabled = true };
        Assert.True(InstalledModFilter.Matches(mod, "bare", InstalledState.Enabled));
        Assert.False(InstalledModFilter.Matches(mod, "bare", InstalledState.Disabled));
        Assert.False(InstalledModFilter.Matches(mod, "", InstalledState.Updatable));
        Assert.False(InstalledModFilter.Matches(mod, "author", InstalledState.All));
        Assert.Equal("bare", mod.ToString());
    }
}
