using AdofaiModManager.Services;
using Microsoft.UI.Xaml;
using Xunit;

namespace AdofaiModManager.Tests;

public sealed class ThemeServiceTests
{
    [Theory]
    [InlineData("light", ElementTheme.Light)]
    [InlineData(" DARK ", ElementTheme.Dark)]
    [InlineData("System", ElementTheme.Default)]
    [InlineData(null, ElementTheme.Default)]
    [InlineData("unknown", ElementTheme.Default)]
    public void SavedPreferenceMapsToWinUITheme(string? setting, ElementTheme theme)
        => Assert.Equal(theme, ThemeService.Resolve(setting));
}
