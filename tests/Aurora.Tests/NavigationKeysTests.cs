using System.Windows.Input;
using AdofaiModManager.Views;
using Xunit;

namespace AdofaiModManager.Tests;

public class NavigationKeysTests
{
    [Theory]
    [InlineData(Key.LeftAlt, Key.None, true)]
    [InlineData(Key.RightAlt, Key.None, true)]
    [InlineData(Key.System, Key.LeftAlt, true)]
    [InlineData(Key.System, Key.RightAlt, true)]
    [InlineData(Key.LeftCtrl, Key.None, false)]
    [InlineData(Key.A, Key.None, false)]
    [InlineData(Key.System, Key.A, false)]
    [InlineData(Key.System, Key.F4, false)]
    [InlineData(Key.System, Key.Space, false)]
    [InlineData(Key.F10, Key.None, false)]
    [InlineData(Key.Tab, Key.None, false)]
    [InlineData(Key.Down, Key.None, false)]
    [InlineData(Key.Right, Key.None, false)]
    public void OnlyTheAltModifierSuppressesTheFocusCue(Key key, Key systemKey, bool suppress)
    {
        Assert.Equal(suppress, NavigationKeys.IsAltModifier(key, systemKey));
    }
}
