using AdofaiModManager.Linux;
using AdofaiModManager.Models;
using AdofaiModManager.Services;
using AdofaiModManager.Services.Sources;
using Xunit;

namespace AdofaiModManager.Tests;

public sealed class PlatformTests
{
    [Theory]
    [InlineData(false, "Demo-Windows.zip", "Demo-Linux.zip")]
    [InlineData(true, "Demo-Linux.zip", "Demo-Windows.zip")]
    public async Task SwitchingInstancesDiscardsIncompatibleFileChoice(bool proton, string previous, string expected)
    {
        using var game = new TestGame();
        if (proton)
            File.Move(Path.Combine(game.Root, SteamGameLocator.GameExeName), Path.Combine(game.Root, "A Dance of Fire and Ice.exe"));
        var platform = RemoteInstaller.Platform(game.Root);
        var version = new ModVersion
        {
            VersionId = "2.0",
            Files =
            [
                new() { Name = previous, Id = "previous" },
                new() { Name = "Demo.zip", Id = "common" },
                new() { Name = expected, Id = "platform", Loaders = ["umm"] },
                new() { Name = "Demo-ML.zip", Id = "melon" },
            ],
        };
        Assert.Equal(2, MainWindow.PreferredVariant(version, platform, previous));
        Assert.Equal(2, MainWindow.PreferredVariant(version, platform, "Demo-ML.zip"));
        Assert.Equal(1, MainWindow.PreferredVariant(version, platform, "Demo.zip"));
        Assert.Equal(expected, SiteInstaller.PreferredFileFor(version, platform)?.Name);

        var detail = new ModDetail { Versions = [version] };
        var installer = new SiteInstaller(new AdofaiToolsClient("https://example.invalid", null), game.Mods());
        var blocked = await installer.InstallAsync(detail, version.Files[0], version.VersionId,
            ct: TestContext.Current.CancellationToken);
        Assert.False(blocked.Success);
        Assert.Contains(platform, blocked.Message);
        Assert.Empty(game.Mods().Scan());
    }

    [Theory]
    [InlineData("linux", "TUFHelper.Windows.3.1.1.zip", null, false)]
    [InlineData("windows", "download", "Mod-linux-x64.zip", false)]
    [InlineData("linux", "download", "Mod.OSX.zip", false)]
    [InlineData("linux", "download", "Demo.Linux.zip", true)]
    [InlineData("windows", "Demo-win-x64.zip", null, true)]
    [InlineData("linux", "WindowSize.zip", null, true)]
    [InlineData("windows", "Common.zip", null, true)]
    public void RedirectedArchiveMustMatchTheInstance(string platform, string name, string? attachment, bool accepted)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/" + name);
        using var response = new HttpResponseMessage { RequestMessage = request };
        response.Content.Headers.ContentType = new("application/zip");
        if (attachment != null)
            response.Content.Headers.ContentDisposition = new("attachment") { FileNameStar = attachment };
        var error = RemoteInstaller.Validate(response, "Demo.zip", "测试", platform);
        Assert.Equal(accepted, error == null);
        if (!accepted) Assert.Contains(platform, error);
    }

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
