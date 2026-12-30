using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using AdofaiModManager.Models;
using AdofaiModManager.Services;
using Xunit;

namespace AdofaiModManager.Tests;

/// <summary>NeoUMM 测试版运行时与多加载器 Mod 管理。</summary>
public sealed class NeoUmmTests
{
    private static NeoUmmService Service(TestGame game) =>
        new(new LoaderService(game.Root), Path.Combine(game.Root, ".test-neoumm-backup"));

    private static void DeployUmm(TestGame game)
    {
        var loader = new LoaderService(game.Root);
        var bundled = new KernelService(loader).GetBundled()!;
        var result = loader.DeployFromDirectory(bundled.Directory);
        Assert.True(result.Success, result.Message);
    }

    private static void WriteAssembly(string path, string name, string version = "1.0.0.0")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var assemblyName = new AssemblyName(name) { Version = new Version(version) };
        var assembly = new PersistedAssemblyBuilder(assemblyName, typeof(object).Assembly);
        assembly.DefineDynamicModule(name);
        assembly.Save(path);
    }

    [Fact]
    public void Install_OverUmm_AndRollback_RestoresOriginalLoader()
    {
        using var game = new TestGame();
        DeployUmm(game);
        game.AddMod("Foo", "Foo", "1.0");
        var loader = new LoaderService(game.Root);
        var originalWinhttp = File.ReadAllBytes(loader.WinhttpPath);
        var originalDoorstop = File.ReadAllText(loader.DoorstopConfigPath);
        var service = Service(game);

        var install = service.InstallBundled();

        Assert.True(install.Success, install.Message);
        var installed = service.Detect();
        Assert.True(installed.Installed);
        Assert.True(installed.Active);
        Assert.Equal("26.1.20", installed.Version);
        Assert.True(installed.IsBundledVersion);
        Assert.True(File.Exists(service.RuntimeDllPath));
        Assert.NotEqual(originalWinhttp, File.ReadAllBytes(loader.WinhttpPath));
        Assert.Contains("UnityModManager\\UnityModManager.dll", File.ReadAllText(loader.DoorstopConfigPath));
        Assert.True(File.Exists(Path.Combine(loader.LoaderPath, "UnityModManager.dll")));
        Assert.Single(new ModService(game.Root).Scan());

        var rollback = service.Rollback();

        Assert.True(rollback.Success, rollback.Message);
        Assert.False(service.Detect().Active);
        Assert.Equal(originalWinhttp, File.ReadAllBytes(loader.WinhttpPath));
        Assert.Equal(originalDoorstop, File.ReadAllText(loader.DoorstopConfigPath));
        Assert.True(loader.Detect().IsInstalled);
        Assert.Single(new ModService(game.Root).Scan());
    }

    [Fact]
    public void Uninstall_RemovesRuntime_RestoresUmm_AndKeepsUserFiles()
    {
        using var game = new TestGame();
        DeployUmm(game);
        var loader = new LoaderService(game.Root);
        var originalWinhttp = File.ReadAllBytes(loader.WinhttpPath);
        var originalDoorstop = File.ReadAllText(loader.DoorstopConfigPath);
        var service = Service(game);
        Assert.True(service.InstallBundled().Success);
        File.WriteAllText(Path.Combine(service.RuntimePath, "Params.xml"), "<Param><ModParams /></Param>");
        File.WriteAllText(Path.Combine(service.RuntimePath, "Log.txt"), "log");

        var uninstall = service.Uninstall();

        Assert.True(uninstall.Success, uninstall.Message);
        Assert.False(service.Detect().Installed);
        Assert.False(service.Detect().Active);
        Assert.Equal(originalWinhttp, File.ReadAllBytes(loader.WinhttpPath));
        Assert.Equal(originalDoorstop, File.ReadAllText(loader.DoorstopConfigPath));
        Assert.True(loader.Detect().IsInstalled);
        Assert.Equal("<Param><ModParams /></Param>", File.ReadAllText(Path.Combine(service.RuntimePath, "Params.xml")));
        Assert.Equal("log", File.ReadAllText(Path.Combine(service.RuntimePath, "Log.txt")));
        Assert.False(File.Exists(service.RuntimeDllPath));
    }

    [Fact]
    public void ActiveNeoUmm_TogglesUmmModInNeoUmmParams()
    {
        using var game = new TestGame();
        DeployUmm(game);
        game.AddMod("Foo", "Foo", "1.0");
        var mods = new ModService(game.Root);
        Assert.True(mods.SetEnabled(Assert.Single(mods.Scan()), false).Success);
        var service = Service(game);
        Assert.True(service.InstallBundled().Success);
        Assert.False(Assert.Single(mods.Scan()).IsEnabled);
        var foo = Assert.Single(mods.Scan());

        var result = mods.SetEnabled(foo, true);

        Assert.True(result.Success, result.Message);
        var neoParams = Path.Combine(game.Root, "UnityModManager", "Params.xml");
        Assert.True(File.Exists(neoParams));
        Assert.Contains("Id=\"Foo\"", File.ReadAllText(neoParams));
        Assert.True(Assert.Single(mods.Scan()).IsEnabled);
    }

    [Fact]
    public void ExternalMods_AreScanned_Toggled_AndUninstalled()
    {
        using var game = new TestGame();
        game.AddMod("Foo", "Foo", "1.0");
        var melonDir = Path.Combine(game.ModsPath, "MyMelon");
        WriteAssembly(Path.Combine(melonDir, "MyMelon.dll"), "MyMelon");
        var bepDir = Path.Combine(game.ModsPath, "MyPlugin");
        var bepDll = Path.Combine(bepDir, "MyPlugin.dll");
        WriteAssembly(bepDll, "MyPlugin");
        File.AppendAllText(bepDll, "BepInPlugin\0");

        var mods = new ModService(game.Root);
        var scanned = mods.Scan();

        Assert.Equal(3, scanned.Count);
        Assert.Equal(ModLoaderKind.Umm, scanned.Single(m => m.Id == "Foo").LoaderKind);
        Assert.Equal(ModLoaderKind.MelonLoader, scanned.Single(m => m.Id == "MyMelon").LoaderKind);
        Assert.Equal(ModLoaderKind.BepInEx, scanned.Single(m => m.Id == "MyPlugin").LoaderKind);

        var melon = scanned.Single(m => m.Id == "MyMelon");
        Assert.True(mods.SetEnabled(melon, false).Success);
        Assert.True(File.Exists(Path.Combine(melonDir, "MyMelon.dll.disabled")));
        Assert.False(File.Exists(Path.Combine(melonDir, "MyMelon.dll")));
        var disabled = Assert.Single(mods.Scan(), m => m.Id == "MyMelon");
        Assert.False(disabled.IsEnabled);
        Assert.True(mods.SetEnabled(disabled, true).Success);
        Assert.True(File.Exists(Path.Combine(melonDir, "MyMelon.dll")));

        var result = mods.Uninstall(Assert.Single(mods.Scan(), m => m.Id == "MyPlugin"));
        Assert.True(result.Success, result.Message);
        Assert.False(Directory.Exists(bepDir));
        Assert.True(Directory.Exists(melonDir));
    }

    [Fact]
    public void DllOnlyZip_UpdatesExistingUmmModAsPatch()
    {
        using var game = new TestGame();
        game.AddMod("AdofaiTweaks", "AdofaiTweaks", "2.9.5",
            ("AdofaiTweaks.dll", "old-dll"), ("GlobalSettings.xml", "keep-settings"));
        var newDll = Path.Combine(game.Root, "new.dll");
        WriteAssembly(newDll, "AdofaiTweaks");
        var zipPath = Path.Combine(game.Root, "AdofaiTweaks-patch.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(newDll, "AdofaiTweaks.dll");
            using (var writer = new StreamWriter(zip.CreateEntry("install-test.ps1").Open())) writer.Write("Write-Host test");
            using (var writer = new StreamWriter(zip.CreateEntry("README.md").Open())) writer.Write("readme");
        }

        var package = LocalPackage.Inspect(zipPath);
        Assert.Equal((LocalPackageKind.Mod, "AdofaiTweaks"), (package.Kind, package.Id));

        var result = game.Mods().InstallFromZip(zipPath, package.Id);

        Assert.True(result.Success, result.Message);
        Assert.Equal("keep-settings", File.ReadAllText(Path.Combine(game.ModsPath, "AdofaiTweaks", "GlobalSettings.xml")));
        Assert.Contains("\"Id\":\"AdofaiTweaks\"", File.ReadAllText(Path.Combine(game.ModsPath, "AdofaiTweaks", "Info.json")));
        Assert.True(AssemblyName.GetAssemblyName(Path.Combine(game.ModsPath, "AdofaiTweaks", "AdofaiTweaks.dll")).Name == "AdofaiTweaks");
        Assert.False(File.Exists(Path.Combine(game.ModsPath, "AdofaiTweaks", "install-test.ps1")));
        Assert.False(File.Exists(Path.Combine(game.ModsPath, "AdofaiTweaks", "README.md")));
        var mod = Assert.Single(game.Mods().Scan());
        Assert.Equal(ModLoaderKind.Umm, mod.LoaderKind);
        Assert.Empty(game.TempFolders());
    }

    [Fact]
    public void ExternalZip_IsInspectedInstalledAndScanned()
    {
        using var game = new TestGame();
        var zipPath = Path.Combine(game.Root, "MelonMod.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var tempDll = Path.Combine(game.Root, "source.dll");
            WriteAssembly(tempDll, "MelonMod");
            zip.CreateEntryFromFile(tempDll, "MelonMod/MelonMod.dll");
        }

        var package = LocalPackage.Inspect(zipPath);

        Assert.Equal((LocalPackageKind.Mod, "MelonMod"), (package.Kind, package.Id));
        var mods = new ModService(game.Root);
        var result = mods.InstallFromZip(zipPath, "MelonMod");
        Assert.True(result.Success, result.Message);
        Assert.True(File.Exists(Path.Combine(game.ModsPath, "MelonMod", "MelonMod.dll")));
        var installed = Assert.Single(mods.Scan());
        Assert.Equal(ModLoaderKind.MelonLoader, installed.LoaderKind);
        Assert.Equal("MelonMod.dll", installed.MainDll);
        Assert.True(installed.IsEnabled);
        Assert.Empty(game.TempFolders());
    }
}
