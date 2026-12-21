using System.Text.Json;
using AdofaiModManager.Models;
using AdofaiModManager.Services;
using Xunit;

namespace AdofaiModManager.Tests;

public class FavoriteInstallTests
{
    private readonly FavoriteInstallIndex _index = new((InstalledMod[])[new InstalledMod { Id = "ExampleId", DisplayName = "Example Mod", IsEnabled = false }]);

    [Fact]
    public void MappingRequiresActualInstallationEvenWhenDisabled()
    {
        var item = new FavoriteMod { DisplayName = "Renamed" };
        Assert.True(_index.Contains(item, "exampleid"));
        Assert.False(new FavoriteInstallIndex([]).Contains(item, "exampleid"));
    }

    [Fact]
    public void NormalizedNameForOldFavoritesDoesNotOverrideExplicitMapping()
    {
        var item = new FavoriteMod { DisplayName = "Example-Mod (UMM)" };
        Assert.True(_index.Contains(item, null));
        Assert.False(_index.Contains(item, "AnotherId"));
        Assert.False(_index.Contains(new FavoriteMod(), null));
    }

    [Fact]
    public void OnlyConfirmedMissingItemsAllowInstallationAndStateIsTemporary()
    {
        var item = new FavoriteMod();
        Assert.False(item.CanInstall);
        item.IsInstalled = true;
        Assert.Equal("已安装", item.InstallLabel);
        Assert.False(item.CanInstall);
        item.IsInstalled = false;
        Assert.True(item.CanInstall);
        Assert.Null(JsonSerializer.Deserialize<FavoriteMod>(JsonSerializer.Serialize(item))!.IsInstalled);
    }
}
