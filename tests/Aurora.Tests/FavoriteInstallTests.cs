using System.Text.Json;
using AdofaiModManager.Models;
using AdofaiModManager.Services;
using AdofaiModManager.Services.Sources;
using Xunit;

namespace AdofaiModManager.Tests;

public class FavoriteInstallTests
{
    [Fact]
    public void FavoriteCannotFollowReplacedOrRemovedSite()
    {
        var original = new AdofaiToolsClient("https://one.example/api/", null);
        var replacement = new AdofaiToolsClient("https://two.example", null);
        var item = new FavoriteMod { SourceId = "custom", SiteIdentity = original.SiteIdentity };
        var saved = JsonSerializer.Deserialize<FavoriteMod>(JsonSerializer.Serialize(item))!;
        Assert.True(saved.MatchesSource("custom", new AdofaiToolsClient("https://ONE.example", null).SiteIdentity));
        Assert.False(saved.MatchesSource("custom", replacement.SiteIdentity));
        Assert.False(saved.MatchesSource(null, original.SiteIdentity));
        saved.SiteIdentity = null;
        Assert.False(saved.MatchesSource("custom", original.SiteIdentity));
        Assert.False(new FavoriteMod { SourceId = "other" }.MatchesSource(null, original.SiteIdentity));
        Assert.True(new FavoriteMod().MatchesSource(null, AdofaiToolsClient.OfficialIdentity));
        Assert.False(new FavoriteMod().MatchesSource(null, original.SiteIdentity));
        Assert.NotEqual(RemoteSources.InstallKey(new AdofaiToolsSource(original, "custom"), "demo"),
            RemoteSources.InstallKey(new AdofaiToolsSource(replacement, "custom"), "demo"));
    }

    [Fact]
    public void ChangingAccessSeparatesCatalogSnapshotsAndKeepsFavoriteIdentity()
    {
        var before = new AdofaiToolsClient("https://one.example", "first-access", "scope1");
        var after = new AdofaiToolsClient("https://one.example", "second-access", "scope2");
        Assert.Equal(before.SiteIdentity, after.SiteIdentity);
        Assert.Equal(before.InstallKey("demo"), after.InstallKey("demo"));
        Assert.NotEqual(before.DetailCacheKey("MOD", "demo"), after.DetailCacheKey("MOD", "demo"));
        Assert.NotEqual(SiteInstaller.CacheKey(before.CatalogCacheId, "demo-1-file"),
            SiteInstaller.CacheKey(after.CatalogCacheId, "demo-1-file"));
        Assert.NotEqual(new AdofaiToolsSource(before).CacheId, new AdofaiToolsSource(after).CacheId);
        Assert.DoesNotContain("second-access", after.CatalogCacheId);
    }

    private readonly FavoriteInstallIndex _index = new([new InstalledMod { Id = "ExampleId", DisplayName = "Example Mod", IsEnabled = false }]);

    [Fact]
    public void OnlineBadgesRequireOneLocalIdAndRespectExplicitMapping()
    {
        var index = new FavoriteInstallIndex([new() { Id = "Demo", DisplayName = "Extra Mod" },
            new() { Id = "Other", DisplayName = "Demo" }, new() { Id = "Third", DisplayName = "Extra.Mod" }]);
        Assert.Null(index.Resolve("Demo", null));
        Assert.Null(index.Resolve("extra-mod", null));
        Assert.Null(index.Resolve("Extra Mod", "Missing"));
        Assert.Equal("Demo", index.Resolve("Extra Mod", null));
        Assert.Equal("Other", index.Resolve("Demo", "Other"));
        Assert.True(index.Contains(new() { DisplayName = "extra-mod" }, null));
    }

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
