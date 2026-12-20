using AdofaiModManager.Linux;
using AdofaiModManager.Models;
using AdofaiModManager.Services;
using AdofaiModManager.Services.Sources;
using Xunit;

namespace AdofaiModManager.Tests;

public sealed class PlatformTests
{
    [Theory]
    [InlineData(false, "linux")]
    [InlineData(true, "windows")]
    public async Task ModlistChoosesPlatformPerInstance(bool proton, string expected)
    {
        using var game = new TestGame();
        if (proton)
            File.Move(Path.Combine(game.Root, SteamGameLocator.GameExeName), Path.Combine(game.Root, "A Dance of Fire and Ice.exe"));

        var platform = RemoteInstaller.Platform(game.Root);
        var source = new ModlistSource();
        RemoteVersion version = new("1.0", null, null, false, [], null);
        var result = await source.ResolveDownloadAsync("sample", version, platform, TestContext.Current.CancellationToken);
        Assert.Equal($"https://modlist.org/api/mods/sample/download?platform={expected}&version=1.0", result!.Url);
    }

    [Fact]
    public async Task NativeGameRejectsWindowsOnlyVersionBeforeDownloading()
    {
        using var game = new TestGame();
        RemoteMod mod = new("modlist", "123", "sample", "Sample", null, null, null,
            [], "1.0", null, 0, 0, null, null, ModLoader.Umm);
        RemoteVersion version = new("1.0", null, null, false, ["windows"], null);
        var result = await new RemoteInstaller(new ModlistSource(), game.Mods())
            .InstallAsync(mod, version, ct: TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Contains("linux", result.Message);
        Assert.Empty(game.Mods().Scan());
    }

    [Theory]
    [InlineData("Demo_1.1-Full.zip", "unitymodmanager", true)]
    [InlineData("Demo_1.1-Full.zip", "umm", true)]
    [InlineData("Demo_1.1-ML.zip", "umm", false)]
    [InlineData("Demo_1.1.zip", "melonloader", false)]
    public void FileChoicesRespectLoaderAndPreserveVariant(string name, string loader, bool supported)
    {
        Assert.Equal(supported, MainWindow.SupportsUmm(new ModVersionFile { Name = name, Loaders = [loader] }));
        Assert.Equal(MainWindow.VariantKey(name.Replace("1.1", "1.2"), "1.2"), MainWindow.VariantKey(name, "1.1"));
    }
}
