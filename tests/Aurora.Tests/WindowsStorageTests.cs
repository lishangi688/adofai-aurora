using System.IO;
using AdofaiModManager.Services;
using Xunit;

namespace AdofaiModManager.Tests;

public sealed class WindowsStorageTests
{
    [Fact]
    public void UninstallLoader_PreservesUserFilesAndReinstallRestoresModStates()
    {
        using var game = new TestGame();
        var loader = new LoaderService(game.Root);
        var service = game.Mods();
        var kernel = new KernelService(loader, Path.Combine(game.Root, "kernels")).GetBundled()!;
        Assert.True(loader.DeployFromDirectory(kernel.Directory).Success);
        game.AddMod("Foo", "Foo", "1.0");
        Assert.True(service.SetEnabled(Assert.Single(service.Scan()), false).Success);
        var config = Path.Combine(loader.LoaderPath, "Config.xml");
        var preset = Path.Combine(loader.LoaderPath, "Profiles", "default.json");
        Directory.CreateDirectory(Path.GetDirectoryName(preset)!);
        File.WriteAllText(config, "<Config Name=\"custom\" />");
        File.WriteAllText(preset, "mine");

        var result = loader.Uninstall();

        Assert.True(result.Success, result.Message);
        Assert.False(loader.Detect().IsInstalled);
        Assert.False(loader.Detect().IsPartial);
        Assert.False(File.Exists(Path.Combine(loader.LoaderPath, "UnityModManager.dll")));
        Assert.Equal("mine", File.ReadAllText(preset));
        Assert.Equal("<Config Name=\"custom\" />", File.ReadAllText(config));
        Assert.True(loader.DeployFromDirectory(kernel.Directory).Success);
        Assert.False(Assert.Single(service.Scan()).IsEnabled);
    }

    [Fact]
    public void OtherInstanceCannotToggleModFromStaleList()
    {
        using var first = new TestGame();
        using var second = new TestGame();
        first.AddMod("Foo", "Foo", "1.0");
        second.AddMod("Foo", "Foo", "1.0");
        var old = Assert.Single(first.Mods().Scan());
        Assert.False(second.Mods().SetEnabled(old, false).Success);
        Assert.False(second.Mods().Params.Exists);
        Assert.True(Assert.Single(second.Mods().Scan()).IsEnabled);
    }

    [Fact]
    public void DuplicateManifestCannotChangeValidatedId()
    {
        using var game = new TestGame();
        game.AddMod("Demo", "Demo", "1.0");
        var zip = game.MakeZip("Demo", "2.0", ("info.json", """{"Id":"Other"}"""));
        Assert.False(game.Mods().InstallFromZip(zip, "Demo").Success);
        var existing = Assert.Single(game.Mods().Scan());
        Assert.Equal("Demo", existing.Id);
        Assert.Equal("1.0", existing.Version);
        Assert.Empty(game.TempFolders());
    }

    [Fact]
    public void ManagerTemporaryNamesCannotBeInstalledAsMods()
    {
        using var game = new TestGame();
        var result = game.Mods().InstallFromZip(game.MakeZip(".aurora-new-demo", "1.0"));
        Assert.False(result.Success);
        Assert.Empty(game.TempFolders());
    }

    [Fact]
    public void UninstallRefusesModFromAnotherInstance()
    {
        using var first = new TestGame();
        using var second = new TestGame();
        first.AddMod("Demo", "Demo", "1.0", ("Settings.xml", "mine"));
        var old = Assert.Single(first.Mods().Scan());
        Assert.False(second.Mods().Uninstall(old).Success);
        Assert.Equal("mine", first.Read("Demo", "Settings.xml"));
    }
}
