using System.IO;
using AdofaiModManager.Services;
using Xunit;

namespace AdofaiModManager.Tests;

public sealed class WindowsStorageTests
{
    [Fact]
    public void RestoredThirdPartyLoaderDoesNotTriggerUmmRepair()
    {
        using var game = new TestGame();
        var loader = new LoaderService(game.Root);
        File.WriteAllText(loader.WinhttpPath, "foreign proxy");
        File.WriteAllText(loader.DoorstopConfigPath, "[General]\ntarget_assembly=BepInEx/core/BepInEx.Preloader.dll\n");
        var kernel = new KernelService(loader, Path.Combine(game.Root, "kernels")).GetBundled()!;
        Assert.True(loader.DeployFromDirectory(kernel.Directory).Success);
        Assert.True(loader.Detect().IsInstalled);
        Assert.True(loader.Uninstall().Success);
        Assert.Equal("foreign proxy", File.ReadAllText(loader.WinhttpPath));
        Assert.False(loader.Detect().IsPartial);
    }

    [Fact]
    public void ReplacedProxyDoesNotReportAWorkingUmmInstallation()
    {
        using var game = new TestGame();
        var loader = new LoaderService(game.Root);
        var kernel = new KernelService(loader, Path.Combine(game.Root, "kernels")).GetBundled()!;
        Assert.True(loader.DeployFromDirectory(kernel.Directory).Success);
        File.WriteAllText(loader.WinhttpPath, "replacement");
        var status = loader.Detect();
        Assert.False(status.IsInstalled);
        Assert.True(status.IsPartial);
    }

    [Fact]
    public void ReleasingAnOperationTwiceDoesNotUnlockAnotherOperation()
    {
        using var first = AppServices.HoldInstance();
        using (AppServices.HoldInstance())
        {
            first.Dispose();
            first.Dispose();
            Assert.True(AppServices.InstanceBusy);
        }
        Assert.False(AppServices.InstanceBusy);
    }

    [Fact]
    public void SteamDetectionIgnoresStaleManifestsButRejectsAmbiguousInstallations()
    {
        using var first = new TestGame();
        using var second = new TestGame();
        static string CreateLibrary(string root)
        {
            var steamApps = Path.Combine(root, "steamapps");
            var path = Directory.CreateDirectory(Path.Combine(steamApps, "common", SteamGameLocator.GameFolderName));
            File.WriteAllText(Path.Combine(steamApps, $"appmanifest_{SteamGameLocator.AppId}.acf"), "");
            return path.FullName;
        }

        var stale = CreateLibrary(first.Root);
        var live = CreateLibrary(second.Root);
        File.WriteAllText(Path.Combine(live, SteamGameLocator.GameExeName), "");
        var locator = new SteamGameLocator([first.Root, second.Root, second.Root + "/"]);
        Assert.Equal(live, Assert.Single(locator.FindCandidates()));
        Assert.True(locator.IsSteamInstall(live));
        Assert.False(locator.IsSteamInstall(stale));
        File.WriteAllText(Path.Combine(stale, SteamGameLocator.GameExeName), "");
        Assert.False(locator.IsSteamInstall(live));
        Assert.False(locator.IsSteamInstall(stale));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GameCannotStartWhilePreparingOrWritingAnInstall(bool preparing)
    {
        using var game = new TestGame();
        var loader = new LoaderService(Path.Combine(game.Root, "missing"));
        using var operation = preparing ? AppServices.HoldInstance() : CriticalWork.Begin("安装测试");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => GameLaunch.StartAsync(loader, false));
        Assert.Contains("操作", error.Message);
        Assert.False(GameLaunch.IsPending(false));
    }

    [Fact]
    public void WritesAreRefusedWhileGameLaunchIsPending()
    {
        using var game = new TestGame();
        var loader = new LoaderService(game.Root);
        var modService = game.Mods();
        game.AddMod("Foo", "Foo", "1.0");
        var mod = Assert.Single(modService.Scan());
        LaunchGate.MarkPending(TimeSpan.FromSeconds(10));
        try
        {
            Assert.False(modService.InstallFromZip(game.MakeZip("Foo", "2.0")).Success);
            Assert.False(modService.Uninstall(mod).Success);
            Assert.False(modService.SetEnabled(mod, false).Success);
            Assert.False(loader.DeployFromDirectory(Path.Combine(new KernelService(loader, Path.Combine(game.Root, "kernels")).BundledPath)).Success);
            Assert.False(loader.Uninstall().Success);
        }
        finally
        {
            LaunchGate.IsPending(true);
        }
    }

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
