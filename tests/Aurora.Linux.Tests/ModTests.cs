using System.IO.Compression;
using System.Runtime.Versioning;
using AdofaiModManager.Services;
using Xunit;

namespace AdofaiModManager.Tests;

public sealed class ModTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StaleListCannotModifyAnotherInstance(bool proton)
    {
        using var first = new TestGame();
        using var second = new TestGame();
        var windows = proton ? second : first;
        File.Move(Path.Combine(windows.Root, SteamGameLocator.GameExeName), Path.Combine(windows.Root, "A Dance of Fire and Ice.exe"));
        first.AddMod("Demo", "Demo", "1.0", ("Settings.xml", "original"));
        second.AddMod("Demo", "Demo", "1.0", ("Settings.xml", "other"));
        var old = Assert.Single(first.Mods().Scan());
        var current = second.Mods();
        Assert.False(current.SetEnabled(old, false).Success);
        Assert.False(current.Uninstall(old).Success);
        Assert.False(current.Params.Exists);
        Assert.Equal("original", first.Read("Demo", "Settings.xml"));
        Assert.Equal("other", second.Read("Demo", "Settings.xml"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GameLaunchRefusesPendingInstallsAndActiveWrites(bool preparing)
    {
        using var game = new TestGame();
        var loader = new LoaderService(Path.Combine(game.Root, "missing"));
        using var operation = preparing ? AppServices.HoldInstance() : CriticalWork.Begin("测试写入");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => GameLaunch.StartAsync(loader, false));
        Assert.Contains("操作", error.Message);
        Assert.False(GameLaunch.IsPending(false));
    }

    [Fact]
    public void LinkedModsRoot_ScanIsReadOnlyAndWritesAreRefused()
    {
        using var game = new TestGame();
        var external = Path.Combine(game.Root, "OtherMods");
        game.AddMod("Demo", "Demo", "1.0");
        Directory.CreateDirectory(Path.Combine(game.ModsPath, ".aurora-new-external"));
        Directory.Move(game.ModsPath, external);
        Directory.CreateSymbolicLink(game.ModsPath, external);
        var service = game.Mods();

        var mod = Assert.Single(service.Scan());
        Assert.False(service.Uninstall(mod).Success);
        Assert.False(service.InstallFromZip(game.MakeZip("Demo", "2.0")).Success);
        Assert.True(Directory.Exists(Path.Combine(external, ".aurora-new-external")));
        Assert.Equal("1.0", Assert.Single(service.Scan()).Version);
    }

    [Fact]
    public void Toggle_DoesNotWriteThroughLinkedManagedDirectory()
    {
        using var game = new TestGame();
        game.AddMod("Demo", "Demo", "1.0");
        var service = game.Mods();
        var data = Directory.CreateDirectory(SteamGameLocator.DataPath(game.Root));
        var external = Directory.CreateDirectory(Path.Combine(game.Root, "OtherManaged"));
        Directory.CreateSymbolicLink(Path.Combine(data.FullName, "Managed"), external.FullName);

        Assert.False(service.SetEnabled(Assert.Single(service.Scan()), false).Success);
        Assert.Empty(external.GetFileSystemInfos());
    }

    [Fact]
    public void OpenLibrary_RemainsReadableWhileNewVersionReplacesIt()
    {
        using var game = new TestGame();
        var folder = game.AddMod("Foo", "Foo", "1.0", ("Foo.dll", "old"));
        using var before = File.OpenText(Path.Combine(folder, "Foo.dll"));

        var result = game.Mods().InstallFromZip(game.MakeZip("Foo", "2.0", ("Foo.dll", "new")));

        // POSIX 允许改名已打开的文件，旧句柄仍指向旧版本。
        Assert.True(result.Success, result.Message);
        Assert.Equal("old", before.ReadToEnd());
        Assert.Equal("new", game.Read("Foo", "Foo.dll"));
        Assert.Empty(game.TempFolders());
    }

    [Fact]
    public void Update_PreservesWorkspaceByHardLink()
    {
        using var game = new TestGame();
        var folder = game.AddMod("缓存", "Foo", "1.0", ("工作区/素材.bin", "data"));
        using var before = File.Open(Path.Combine(folder, "工作区", "素材.bin"),
            FileMode.Open, FileAccess.Write, FileShare.ReadWrite);

        var result = game.Mods().InstallFromZip(game.MakeZip("Foo", "2.0"));

        Assert.True(result.Success, result.Message);
        // 从旧句柄写入，在新路径能立刻读到变化，说明仍然是同一个 inode。
        before.WriteByte((byte)'D');
        before.Flush();
        Assert.Equal("Data", game.Read("Foo", "工作区", "素材.bin"));
    }

    [Fact]
    public void WindowsZip_NormalizesManifestAndSeparators_RejectsTraversal()
    {
        using var game = new TestGame();
        var file = Path.Combine(game.Root, "Demo.zip");
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            zip.CreateEntry(@"Demo\目录\");
            using (var writer = new StreamWriter(zip.CreateEntry(@"Demo\INFO.JSON").Open()))
                writer.Write("""{"Id":"Demo"}""");
            using (var writer = new StreamWriter(zip.CreateEntry(@"Demo\目录\Demo.dll").Open()))
                writer.Write("library");
            using (var writer = new StreamWriter(zip.CreateEntry(@"Demo\..\..\outside.txt").Open()))
                writer.Write("outside");
        }

        var result = game.Mods().InstallFromZip(file);

        Assert.True(result.Success, result.Message);
        Assert.Equal("Demo", Assert.Single(game.Mods().Scan()).Id);
        Assert.True(File.Exists(Path.Combine(game.ModsPath, "Demo", "Info.json")));
        Assert.Equal("library", game.Read("Demo", "目录", "Demo.dll"));
        Assert.False(File.Exists(Path.Combine(game.Root, "outside.txt")));
    }

    [Fact]
    public void DuplicateManifest_RefusedBeforeReplacingExistingMod()
    {
        using var game = new TestGame();
        game.AddMod("Demo", "Demo", "1.0");
        var zip = game.MakeZip("Demo", "2.0", ("info.json", """{"Id":"Wrong"}"""));

        var result = game.Mods().InstallFromZip(zip, expectedId: "Demo");

        Assert.False(result.Success);
        Assert.Equal("1.0", Assert.Single(game.Mods().Scan()).Version);
        Assert.Empty(game.TempFolders());
    }

    [Fact]
    public void CaseSensitiveFolders_PreferExactMatchAndFindLegacyManifest()
    {
        using var game = new TestGame();
        game.AddMod("foo", "Foo", "1.0", ("setting", "other"));
        var current = game.AddMod("Foo", "Foo", "1.1", ("setting", "preferred"));
        File.Move(Path.Combine(current, "Info.json"), Path.Combine(current, "info.json"));
        Assert.Equal(2, game.Mods().Scan().Count);

        var result = game.Mods().InstallFromZip(game.MakeZip("Foo", "2.0"));

        Assert.True(result.Success, result.Message);
        Assert.Equal("2.0", Assert.Single(game.Mods().Scan()).Version);
        Assert.Equal("preferred", game.Read("Foo", "setting"));
        Assert.False(Directory.Exists(Path.Combine(game.ModsPath, "foo")));
        Assert.False(File.Exists(Path.Combine(current, "info.json")));
    }

    [Fact]
    public void NativeInstall_CanToggleAndUninstallMod()
    {
        using var game = new TestGame();
        var mods = game.Mods();
        Assert.Equal(Path.Combine(game.Root, "ADanceOfFireAndIce_Data", "Managed", "UnityModManager"), mods.LoaderPath);
        Assert.True(mods.InstallFromZip(game.MakeZip("Foo", "1.0")).Success);
        var mod = Assert.Single(mods.Scan());

        Assert.True(mods.SetEnabled(mod, false).Success);
        Assert.False(Assert.Single(mods.Scan()).IsEnabled);
        Assert.True(mods.SetEnabled(mod, true).Success);
        Assert.True(Assert.Single(mods.Scan()).IsEnabled);
        Assert.True(mods.Uninstall(mod).Success);
        Assert.Empty(mods.Scan());
    }

    [Fact]
    public void LinkedFolder_IsNeitherReplacedNorUninstalled()
    {
        using var game = new TestGame();
        var source = game.AddMod(Path.Combine(game.Root, "Source"), "Foo", "1.0", ("keep", "original"));
        var link = Directory.CreateSymbolicLink(Path.Combine(game.ModsPath, "Foo"), source);
        var mods = game.Mods();

        Assert.False(mods.InstallFromZip(game.MakeZip("Foo", "2.0")).Success);
        Assert.False(mods.Uninstall(Assert.Single(mods.Scan())).Success);
        Assert.Equal(source, link.LinkTarget);
        Assert.Equal("original", game.Read("Foo", "keep"));
        Assert.Empty(game.TempFolders());
    }

    [Fact]
    public void LinkedWorkspace_DoesNotRecurseOrLoseOldVersion()
    {
        using var game = new TestGame();
        var folder = game.AddMod("Demo", "Demo", "1.0");
        Directory.CreateSymbolicLink(Path.Combine(folder, "workspace"), folder);

        var result = game.Mods().InstallFromZip(game.MakeZip("Demo", "2.0"));

        Assert.False(result.Success);
        Assert.Contains("符号链接", result.Message);
        Assert.Equal("1.0", Assert.Single(game.Mods().Scan()).Version);
        Assert.Empty(game.TempFolders());
    }

    [Theory]
    [InlineData(@"..\outside")]
    [InlineData(@"C:\Games")]
    [InlineData("Foo:Bar")]
    [InlineData(".aurora-new-system")]
    public void InvalidCrossPlatformNames_Refused(string id) => Assert.False(ModService.IsSafeFolderName(id));

    [Fact]
    public void Xdg_UsesAbsoluteOverridesAndDoesNotRequirePreexistingFolders()
    {
        using var game = new TestGame();
        var root = Path.Combine(game.Root, "new-config");
        Assert.Equal(Path.Combine(root, "AdofaiModManager"), AppPaths.XdgDirectory(root, ".config"));
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "AdofaiModManager"),
            AppPaths.XdgDirectory("relative", ".config"));
        Assert.Equal(AppPaths.DataDirectory, new SettingsService().ConfigDirectory);
        Assert.True(Path.IsPathFullyQualified(AppPaths.LogDirectory));
        Assert.True(Path.IsPathFullyQualified(AppPaths.CacheDirectory));
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public void AtomicConfigWrite_KeepsCredentialsPrivateAcrossReplacements()
    {
        using var game = new TestGame();
        var path = Path.Combine(game.Root, "config", "settings.json");
        AppPaths.WriteAllTextAtomic(path, "first");
        AppPaths.WriteAllTextAtomic(path, "second");
        Assert.Equal("second", File.ReadAllText(path));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }
}
