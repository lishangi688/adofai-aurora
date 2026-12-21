using Key = Windows.System.VirtualKey;
using AdofaiModManager.Views;
using Xunit;

namespace AdofaiModManager.Tests;

public class NavigationKeysTests
{
    [Theory]
    [InlineData(Key.LeftMenu, Key.None, true)]
    [InlineData(Key.RightMenu, Key.None, true)]
    [InlineData(Key.Menu, Key.LeftMenu, true)]
    [InlineData(Key.Menu, Key.RightMenu, true)]
    [InlineData(Key.LeftControl, Key.None, false)]
    [InlineData(Key.A, Key.None, false)]
    [InlineData(Key.Menu, Key.A, false)]
    [InlineData(Key.Menu, Key.F4, false)]
    [InlineData(Key.Menu, Key.Space, false)]
    [InlineData(Key.Menu, Key.Menu, true)]
    [InlineData(Key.Menu, Key.None, true)]
    [InlineData(Key.F10, Key.None, false)]
    [InlineData(Key.Tab, Key.None, false)]
    [InlineData(Key.Down, Key.None, false)]
    [InlineData(Key.Right, Key.None, false)]
    public void OnlyTheAltModifierSuppressesTheFocusCue(Key key, Key originalKey, bool suppress)
    {
        Assert.Equal(suppress, NavigationKeys.IsAltModifier(key, originalKey));
    }
}
