using System.IO;
using System.Text.Json;
using AdofaiModManager.Models;
using AdofaiModManager.Services;
using Xunit;

namespace AdofaiModManager.Tests;

public class InstanceTests
{
    [Fact]
    public void MissingLegacyDirectoryRetainsIdentityAndVersionUntilRelocated()
    {
        using var game = new TestGame();
        var missing = Path.Combine(game.Root, "moved");
        var settings = new AppSettings { GamePath = missing, GameVersionOverride = "3.3" };
        var catalog = new InstanceCatalog(settings);
        catalog.Initialize(false);
        var original = Assert.Single(catalog.Items);
        Assert.Equal(missing, original.Path);
        catalog.Register(game.Root, original);
        Assert.Same(original, catalog.Active);
        Assert.Equal(game.Root, settings.GamePath);
        Assert.Equal("3.3", settings.GameVersionOverride);
    }

    [Fact]
    public void MigrationAndSwitchRoundTrip()
    {
        using var a = new TestGame();
        using var b = new TestGame();
        var settings = new AppSettings { GamePath = a.Root, GameVersionOverride = "3.4" };
        var catalog = new InstanceCatalog(settings);
        catalog.Initialize(false);
        var first = Assert.Single(catalog.Items);
        var second = catalog.Register(b.Root);
        Assert.Same(first, catalog.Active);
        catalog.Activate(second);
        Assert.Null(settings.GameVersionOverride);
        Assert.Equal(b.Root, settings.GamePath);
        var restored = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;
        catalog = new InstanceCatalog(restored);
        catalog.Initialize(true);
        Assert.Equal(second.Id, catalog.Active!.Id);
        catalog.Activate(catalog.Items[0]);
        Assert.False(catalog.Active!.PreferSteam);
        Assert.Equal("3.4", restored.GameVersionOverride);
        Assert.Equal(a.Root, restored.GamePath);
    }

    [Fact]
    public void DuplicateAndInvalidPathsLeaveActiveAlone()
    {
        using var game = new TestGame();
        var catalog = new InstanceCatalog(new());
        var item = catalog.Register(game.Root);
        Assert.Throws<InvalidOperationException>(() => catalog.Register(game.Root.ToUpperInvariant() + "/"));
        Assert.Throws<InvalidOperationException>(() => catalog.Register(game.ModsPath, item));
        Assert.Equal(game.Root, catalog.Active!.Path);
    }

    [Fact]
    public void RelocationAndRemovalOnlyChangeRecords()
    {
        using var a = new TestGame();
        using var b = new TestGame();
        var settings = new AppSettings();
        var catalog = new InstanceCatalog(settings);
        var item = catalog.Register(a.Root);
        var saved = b.AddMod("Demo", "Demo", "1", ("preset.txt", "keep"));
        catalog.Register(b.Root, item);
        Assert.Equal(b.Root, settings.GamePath);
        Assert.Single(new ModService(settings.GamePath!).Scan(false));
        catalog.Remove(item);
        Assert.Null(settings.GamePath);
        Assert.Equal("", settings.ActiveInstanceId);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(saved, "preset.txt")));
        Assert.True(InstanceCatalog.Valid(a.Root));
    }
}
