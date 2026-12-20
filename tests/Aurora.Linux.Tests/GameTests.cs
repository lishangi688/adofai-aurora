using System.Diagnostics;
using AdofaiModManager.Services;
using Xunit;

namespace AdofaiModManager.Tests;

public sealed class GameTests : IDisposable
{
    private const string Native = "ADanceOfFireAndIce";
    private const string Windows = "A Dance of Fire and Ice.exe";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("aurora-linux-");

    public void Dispose() => _root.Delete(true);

    private static string MakeGame(string directory, string executable = Native)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, executable), "");
        return directory;
    }

    [Theory]
    [InlineData(" /home/me/Steam Library/ ", "/home/me/Steam Library")]
    [InlineData(@"/tmp/a\b///", @"/tmp/a\b")]
    [InlineData("/", "/")]
    [InlineData("///", "/")]
    [InlineData(" ", "")]
    public void NativePathSeparatorsAndRootArePreserved(string input, string expected) =>
        Assert.Equal(expected, SteamGameLocator.NormalizePath(input));

    [Fact]
    public void NativeAndProtonUseTheirOwnUnityData()
    {
        var game = MakeGame(_root.FullName, Windows);
        Assert.True(InstanceCatalog.Valid(game));
        Assert.True(SteamGameLocator.IsProton(game));
        Assert.Equal(Path.Combine(game, Windows), SteamGameLocator.ExecutablePath(game));
        var windowsData = Directory.CreateDirectory(Path.Combine(game, "A Dance of Fire and Ice_Data")).FullName;
        File.WriteAllText(Path.Combine(windowsData, "globalgamemanagers"), "\0v2.9.8\0");
        Assert.Equal("2.9.8", GameVersionReader.TryRead(game));

        // 切换 Steam 兼容性选项后可能有残留文件，原生程序优先。
        MakeGame(game);
        Assert.False(SteamGameLocator.IsProton(game));
        Assert.Equal(Path.Combine(game, Native), SteamGameLocator.ExecutablePath(game));
        Assert.Null(GameVersionReader.TryRead(game));
        var nativeData = Directory.CreateDirectory(Path.Combine(game, Native + "_Data")).FullName;
        File.WriteAllText(Path.Combine(nativeData, "globalgamemanagers"), "\0v3.1.0\0");
        Assert.Equal("3.1.0", GameVersionReader.TryRead(game));
    }

    [Fact]
    public void InstancesAndVersionCacheRespectCaseButResolveDirectoryLinks()
    {
        var upper = MakeGame(Path.Combine(_root.FullName, "Library", "Game"));
        var lower = MakeGame(Path.Combine(_root.FullName, "library", "Game"));
        var alias = Directory.CreateSymbolicLink(Path.Combine(_root.FullName, "alias"), "Library");
        var catalog = new InstanceCatalog(new());
        var first = catalog.Register(upper);
        var second = catalog.Register(lower);
        Assert.NotEqual(first.Id, second.Id);
        var alternate = Path.Combine(alias.FullName, "Game");
        Assert.Same(first, catalog.Find(alternate));
        Assert.Throws<InvalidOperationException>(() => catalog.Register(alternate));
        Assert.False(InstanceCatalog.Valid(Path.Combine(_root.FullName, "LIBRARY", "Game")));

        var timestamp = DateTime.UtcNow;
        foreach (var (path, version) in new[] { (upper, "3.1.0"), (lower, "3.2.0") })
        {
            var data = Directory.CreateDirectory(SteamGameLocator.DataPath(path));
            var file = Path.Combine(data.FullName, "globalgamemanagers");
            File.WriteAllText(file, "v" + version);
            File.SetLastWriteTimeUtc(file, timestamp);
            Assert.Equal(version, GameVersionReader.TryRead(path));
        }
    }

    [Fact]
    public void SteamReadsExtraLibrariesAndOnlyLaunchesAnUnambiguousInstall()
    {
        var root = Directory.CreateDirectory(Path.Combine(_root.FullName, "Steam")).FullName;
        var alias = Directory.CreateSymbolicLink(Path.Combine(_root.FullName, "SteamLink"), root).FullName;
        var library = Path.Combine(_root.FullName, "冰与火之舞 Library");
        var game = MakeGame(Path.Combine(library, "steamapps/common", SteamGameLocator.GameFolderName));
        var config = Directory.CreateDirectory(Path.Combine(root, "config"));
        File.WriteAllText(Path.Combine(config.FullName, "libraryfolders.vdf"),
            $"\"libraryfolders\" {{ \"0\" {{ \"path\" \"{alias}\" }} \"1\" {{ \"path\" \"{library}\" }} }}");
        var locator = new SteamGameLocator([root, alias]);
        Assert.Equal([root, library], locator.FindSteamLibraries());
        Assert.Equal(game, locator.FindBest());
        Assert.False(locator.IsSteamInstall(game));

        File.WriteAllText(Path.Combine(library, "steamapps/appmanifest_977950.acf"), "");
        var gameLink = Directory.CreateSymbolicLink(Path.Combine(_root.FullName, "GameLink"), game);
        Assert.True(locator.IsSteamInstall(gameLink.FullName));
        Assert.False(locator.IsSteamInstall(MakeGame(Path.Combine(_root.FullName, "other"))));

        var second = MakeGame(Path.Combine(root, "steamapps/common", SteamGameLocator.GameFolderName));
        File.WriteAllText(Path.Combine(root, "steamapps/appmanifest_977950.acf"), "");
        Assert.False(locator.IsSteamInstall(game));
        Assert.False(locator.IsSteamInstall(second));
    }

    [Fact]
    public void SharedSteamappsDirectoryCountsAsOneGame()
    {
        var steam = _root.CreateSubdirectory("Steam");
        var other = _root.CreateSubdirectory("SteamAlias");
        var apps = steam.CreateSubdirectory("steamapps");
        var game = MakeGame(Path.Combine(apps.FullName, "common", SteamGameLocator.GameFolderName));
        Directory.CreateSymbolicLink(Path.Combine(other.FullName, "steamapps"), apps.FullName);
        File.WriteAllText(Path.Combine(apps.FullName, "appmanifest_977950.acf"), "");
        var locator = new SteamGameLocator([steam.FullName, other.FullName]);

        Assert.Equal(game, Assert.Single(locator.FindCandidates()));
        Assert.True(locator.IsSteamInstall(game));
    }

    [Fact]
    public void WineProcessProtectsGameUntilExit()
    {
        // 用临时 shell 模拟保留 wine64 进程名的启动器，标准输入控制存活时间。
        var wine = Path.Combine(_root.FullName, "wine64");
        var script = Path.Combine(_root.FullName, Windows);
        File.Copy("/bin/sh", wine);
        File.WriteAllText(script, "read answer\n");
        using var process = Process.Start(new ProcessStartInfo(wine)
        {
            ArgumentList = { script }, RedirectStandardInput = true,
        })!;
        try
        {
            Assert.True(SteamGameLocator.IsGameRunning());
            using var game = new TestGame();
            var attempt = game.Mods().InstallFromZip(game.MakeZip("Demo", "1.0"));
            Assert.False(attempt.Success);
            Assert.Equal(SteamGameLocator.GameRunningMessage, attempt.Message);
        }
        finally
        {
            process.StandardInput.Close();
            if (!process.WaitForExit(5000)) process.Kill();
        }
    }

    [Fact]
    public void NativeProcessDetectedDespiteTruncatedLinuxProcessName()
    {
        // 使用临时副本，确保 /proc/<pid>/exe 指向游戏同名文件，不启动用户的游戏。
        var executable = Path.Combine(_root.FullName, Native);
        File.Copy("/bin/sleep", executable);
        using var process = Process.Start(executable, "30")!;
        try
        {
            Assert.True(SteamGameLocator.IsGameRunning());
            using var game = new TestGame();
            var pending = game.AddMod(".aurora-old-test", "Demo", "1.0");
            Assert.Empty(game.Mods().Scan());
            Assert.True(Directory.Exists(pending));
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            process.WaitForExit();
        }
    }

    [Theory]
    [InlineData("Z:\\Steam\\A Dance of Fire and Ice.exe\0-windowed\0", true)]
    [InlineData("/home/user/My Library/A Dance of Fire and Ice.exe\0", true)]
    [InlineData("/opt/Proton/bin/wine64\0Z:\\Steam\\A Dance of Fire and Ice.exe\0-windowed", true)]
    [InlineData("wine\0/home/user/My Library/A Dance of Fire and Ice.exe\0", true)]
    [InlineData("wine64\0editor.exe\0A Dance of Fire and Ice.exe\0", false)]
    [InlineData("wineserver\0A Dance of Fire and Ice.exe\0", false)]
    [InlineData("editor.exe\0A Dance of Fire and Ice.exe\0", false)]
    [InlineData("A Dance of Fire and Ice.exe.old", false)]
    public void WineMatchesTheExecutableOnly(string command, bool expected) =>
        Assert.Equal(expected, SteamGameLocator.IsWineGameCommand(command));
}
