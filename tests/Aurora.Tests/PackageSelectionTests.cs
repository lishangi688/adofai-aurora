using System.Net;
using System.Net.Http;
using System.Text.Json;
using AdofaiModManager.Models;
using AdofaiModManager.Services;
using AdofaiModManager.Services.Sources;
using Xunit;

namespace AdofaiModManager.Tests;

public sealed class PackageSelectionTests
{
    private sealed class Reply(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }

    [Theory]
    [InlineData("windows", "Demo_3.2.0.Windows.zip")]
    [InlineData("linux", "Demo_3.2.0.Linux.zip")]
    public async Task TufTagPageResolvesOnlyTheMatchingPlatform(string platform, string expected)
    {
        using var http = new HttpClient(new Reply("""
            {"tag_name":"v3.2.0","assets":[
              {"name":"Demo_3.2.0.Linux.zip","browser_download_url":"https://example.invalid/linux.zip"},
              {"name":"Demo_3.2.0.OSX.zip","browser_download_url":"https://example.invalid/osx.zip"},
              {"name":"Demo_3.2.0.Windows.zip","browser_download_url":"https://example.invalid/windows.zip"},
              {"name":"Demo_ML_win.zip","browser_download_url":"https://example.invalid/ml.zip"}]}
            """));
        var slug = Guid.NewGuid().ToString("N");
        var page = $"https://github.com/example/{slug}/releases/tag/v3.2.0";
        var parsed = GitHubReleaseAssets.TagPage(page);
        Assert.Equal($"https://api.github.com/repos/example/{slug}/releases/tags/v3.2.0", parsed?.ApiUrl);
        var version = new RemoteVersion("3.2.0", null, null, false, [], page);
        var download = await new TufSource(http).ResolveDownloadAsync(slug, version, platform, TestContext.Current.CancellationToken);
        Assert.NotNull(download);
        Assert.Equal(expected, download.FileName);
        Assert.Equal($"https://example.invalid/{platform}.zip", download.Url);
    }

    [Theory]
    [InlineData("https://github.com/a/b/releases/latest")]
    [InlineData("https://github.com/a/b/releases/download/v2/example.zip")]
    [InlineData("https://example.invalid/a/b/releases/tag/v2")]
    public void NonTagLinksAreNotRewritten(string url) => Assert.Null(GitHubReleaseAssets.TagPage(url));

    [Theory]
    [InlineData("Demo.Windows.Lite.zip", "Demo.Windows.Full.zip", null)]
    [InlineData("Demo_ML_win.zip", "Demo.Linux.zip", null)]
    [InlineData("Demo.zip", "Demo.Windows.zip", "Demo.Windows.zip")]
    [InlineData("Demo.zip", "Other.Windows.zip", "Demo.zip")]
    [InlineData("Demo.zip", "DemoTools.Windows.zip", "Demo.zip")]
    [InlineData("Demo.zip", "DemoBar.Windows.zip", "Demo.zip")]
    [InlineData("Other.zip", "Demo.zip", "Demo.zip")]
    [InlineData("Demo.MacOS.zip", "Demo.zip", "Demo.zip")]
    public void SelectZipDeclinesAmbiguousOrIncompatibleFiles(string first, string second, string? expected)
    {
        var release = JsonSerializer.SerializeToElement(new
        {
            assets = new[] { first, second }.Select(name => new { name, browser_download_url = $"https://example.invalid/{name}" }),
        });
        Assert.Equal(expected, GitHubReleaseAssets.SelectZip(release, "Demo", "windows")?.Name);
    }

    [Fact]
    public async Task ManualRefreshAndPlatformSwitchDoNotReuseCachedGitHubResults()
    {
        using var game = new TestGame();
        var store = new UpdateSourceStore(System.IO.Path.Combine(game.Root, "sources.json"));
        var github = new GitHubUpdateService(store);
        var source = new UpdateSource { Kind = UpdateSourceKind.None };
        var ct = TestContext.Current.CancellationToken;
        var id = Guid.NewGuid().ToString("N");
        var first = await github.CheckAsync(source, id, "1.0", ct);
        Assert.Same(first, await github.CheckAsync(source, id, "1.0", ct));
        Assert.NotSame(first, await new GitHubUpdateService(store, "linux").CheckAsync(source, id, "1.0", ct));
        GitHubUpdateService.InvalidateProbe();
        Assert.NotSame(first, await github.CheckAsync(source, id, "1.0", ct));
    }

    [Fact]
    public async Task TufGenericEndpointIsOnlyUsedForTheLatestVersion()
    {
        using var http = new HttpClient(new Reply("""
            {"mod":{"version":"3.0","versions":[
              {"version":"1.0"},
              {"version":"2.0","platformDownloadUrls":{"windows":"https://example.invalid/2.zip"}},
              {"version":"3.0"}]}}
            """));
        var source = new TufSource(http);
        var slug = Guid.NewGuid().ToString("N");
        var ct = TestContext.Current.CancellationToken;
        var detail = await source.GetModDetailAsync(slug, ct);
        Assert.NotNull(detail);
        var old = detail.FindVersion("1.0")!;
        Assert.False(old.HasInstallFile);
        Assert.True(detail.FindVersion("v2.0")!.HasInstallFile);
        Assert.True(detail.FindVersion()!.HasInstallFile);
        Assert.Null(await source.ResolveDownloadAsync(slug, old, "windows", ct));
        var direct = old with { DirectUrl = "https://example.invalid/1.zip" };
        Assert.Equal(direct.DirectUrl, (await source.ResolveDownloadAsync(slug, direct, "windows", ct))?.Url);
        var second = await source.ResolveDownloadAsync(slug, detail.FindVersion("2.0")!, "windows", ct);
        Assert.Equal("https://example.invalid/2.zip", second?.Url);
        var current = await source.ResolveDownloadAsync(slug, detail.FindVersion()!, "windows", ct);
        Assert.EndsWith("/download?platform=windows", current?.Url);
    }

    [Fact]
    public async Task TufUsesEquivalentLabelOnlyForUniquePlatformLink()
    {
        using var http = new HttpClient(new Reply("""
            {"mod":{"latestVersion":{"version":"v3.0","platformDownloadUrls":{"windows":"https://example.invalid/3.zip"}},
              "versions":[{"version":"3.0"},{"version":"v2.0"},{"version":"2.0"},
                {"version":"1.0","platformDownloadUrls":{"linux":"https://example.invalid/linux.zip"}}]}}
            """));
        var source = new TufSource(http);
        var slug = Guid.NewGuid().ToString("N");
        var ct = TestContext.Current.CancellationToken;
        var detail = await source.GetModDetailAsync(slug, ct);
        Assert.NotNull(detail);
        var current = detail.FindVersion()!;
        Assert.Equal("3.0", current.VersionId);
        Assert.True(current.HasInstallFile);
        Assert.Equal("https://example.invalid/3.zip", (await source.ResolveDownloadAsync(slug, current, "windows", ct))?.Url);
        Assert.Null(await source.ResolveDownloadAsync(slug, current with { VersionId = " 2.0 " }, "windows", ct));
        Assert.False(detail.FindVersion("1.0")!.HasInstallFile);
    }

    [Fact]
    public async Task ModlistRetainsLinuxHistoryWithoutOfferingWindowsDownloads()
    {
        using var http = new HttpClient(new Reply("""
            {"mod":{"name":"Demo","latestVersion":"v3.0","versions":[
              {"version":"3.0","availablePlatforms":["linux"]},
              {"version":"2.0","availablePlatforms":[{"name":"Windows"}]},
              {"version":"1.0"}]}}
            """));
        var source = new ModlistSource(http);
        var slug = Guid.NewGuid().ToString("N");
        var ct = TestContext.Current.CancellationToken;
        var detail = await source.GetModDetailAsync(slug, ct);
        Assert.NotNull(detail);
        Assert.False(detail.Mod.HasInstallFile);
        Assert.Equal(3, detail.Mod.History!.Count);
        Assert.Equal([false, true, true], detail.Versions.Select(v => v.HasInstallFile));
        Assert.Null(await source.ResolveDownloadAsync(slug, detail.FindVersion()!, "windows", ct));
        Assert.NotNull(await source.ResolveDownloadAsync(slug, detail.FindVersion()!, "linux", ct));
        Assert.EndsWith("&version=2.0", (await source.ResolveDownloadAsync(slug, detail.FindVersion("v2.0")!, "windows", ct))?.Url);
    }

    [Fact]
    public async Task InvalidCatalogFromAnOlderCacheIsRefetched()
    {
        using var http = new HttpClient(new Reply("""{"version":"2.0"}"""));
        var key = $"https://example.invalid/{Guid.NewGuid():N}";
        SourceCache.Set(key, "<html>temporary failure</html>", TimeSpan.FromMinutes(10));
        using var doc = await SourceHttp.GetJsonCachedAsync(http, key, TimeSpan.FromMinutes(10),
            TestContext.Current.CancellationToken);
        Assert.Equal("2.0", doc.RootElement.GetProperty("version").GetString());
    }

    [Fact]
    public async Task InvalidJsonCannotReplaceThePreviousCatalog()
    {
        using var http = new HttpClient(new Reply("<html>temporary failure</html>"));
        var key = $"https://example.invalid/{Guid.NewGuid():N}";
        SourceCache.Set(key, """{"version":"1.0"}""", TimeSpan.FromSeconds(-1));
        using var doc = await SourceHttp.GetJsonCachedAsync(http, key, TimeSpan.FromMinutes(10),
            TestContext.Current.CancellationToken);
        Assert.Equal("1.0", doc.RootElement.GetProperty("version").GetString());
        Assert.True(SourceCache.TryGetStale(key, out var cached));
        Assert.Equal("""{"version":"1.0"}""", cached);
    }

    private static ModVersionFile Package(string name, params string[] loaders) =>
        new() { Id = name, Name = name, Loaders = [.. loaders] };

    private static ModDetail Detail(params ModVersionFile[] stableFiles) => new()
    {
        LatestVersion = new ModLatestVersion { VersionId = "2.0" },
        Versions =
        [
            new ModVersion { VersionId = "3.0-beta", Files = [Package("beta.zip", "unitymodmanager")] },
            new ModVersion { VersionId = "2.0", Files = [.. stableFiles] },
        ],
    };

    [Fact]
    public void AuthorSelectedReleaseTakesPriorityOverFirstVersion()
    {
        var stable = Package("stable.zip", "unitymodmanager");
        Assert.Same(stable, Detail(stable).PreferredFile);
    }

    [Fact]
    public void MissingReleaseOrEmptyFileListNeverFallsBackToBeta()
    {
        var detail = Detail();
        Assert.Null(detail.PreferredFile);
        detail.Versions.RemoveAt(1);
        Assert.Null(detail.PreferredFile);
    }

    [Fact]
    public void UntaggedLegacyFilesWorkButExplicitUmmWinsWithinTheRelease()
    {
        var legacy = Package("legacy.zip");
        var umm = Package("umm.zip", "UMM");
        var detail = Detail(legacy, umm);
        detail.Versions.RemoveAt(0);
        Assert.Same(umm, detail.PreferredFile);
        detail.LatestVersion = null;
        detail.Versions[0].Files.Remove(umm);
        Assert.Same(legacy, detail.PreferredFile);
    }

    [Theory]
    [InlineData("Demo_ML.zip", "unitymodmanager")]
    [InlineData("Demo.zip", "melonloader")]
    [InlineData("Demo.zip", "bepinex")]
    public void IncompatiblePackageIsNotSelected(string name, string loader)
    {
        var detail = Detail(Package(name, loader));
        detail.Versions.RemoveAt(0);
        Assert.Null(detail.PreferredFile);
    }

    [Fact]
    public void PreserveExplicitFileAcrossRefreshAndNeverReplaceAMissingVariant()
    {
        var detail = Detail(Package("full.zip"), Package("basic.zip"));
        var favorite = new FavoriteMod { VersionLabel = "v2.0", FileId = "full.zip" };
        var refreshed = Detail(Package("basic.zip"), Package("full.zip"));
        var version = refreshed.FindVersion(favorite.VersionLabel)!;
        Assert.Equal(detail.PreferredFile?.Id, version.FindFile(favorite.FileId)?.Id);
        version.Files.RemoveAt(1);
        Assert.Null(version.FindFile(favorite.FileId));
        Assert.Equal("basic.zip", version.FindFile(null)?.Id);
        version.Files.Add(Package("full.zip", "melonloader"));
        Assert.Null(version.FindFile(favorite.FileId));
    }

    [Fact]
    public void EquivalentVersionMustBeUniqueUnlessTheRawLabelMatches()
    {
        var detail = Detail(Package("stable.zip"));
        detail.LatestVersion!.VersionId = " v2.0 ";
        Assert.Equal("stable.zip", detail.PreferredFile?.Id);
        detail.Versions.Add(new() { VersionId = "v2.0", Files = [Package("other.zip")] });
        Assert.Null(detail.FindVersion());
        Assert.Equal("other.zip", detail.FindVersion("v2.0")?.PreferredFile?.Id);
        Assert.Equal("stable.zip", detail.FindVersion("2.0")?.PreferredFile?.Id);
        detail.Versions.Add(new() { VersionId = "2.0" });
        Assert.Null(detail.FindVersion("2.0"));
        Assert.Null(detail.FindVersion("20"));
    }

    [Fact]
    public void ExplicitVersionDoesNotSilentlySwitchToLatestOnEitherSource()
    {
        var detail = Detail(Package("stable.zip"));
        Assert.Equal("beta.zip", detail.FindVersion("3.0-BETA")?.PreferredFile?.Name);
        Assert.Null(detail.FindVersion("1.0"));

        var remote = new RemoteModDetail(
            new RemoteMod("test", "mod", "mod", "Mod", null, null, null, [], "2.0", null, 0, 0, null, null, ModLoader.Umm),
            null, [new("3.0-beta", null, null, true, [], null), new("2.0", null, null, false, [], null)]);
        Assert.Equal("2.0", remote.FindVersion()?.VersionId);
        Assert.Equal("3.0-beta", remote.FindVersion("3.0-BETA")?.VersionId);
        Assert.Null(remote.FindVersion("1.0"));
    }

    [Fact]
    public async Task InstallerRejectsFileFromAnotherVersionBeforeRequestingDownload()
    {
        using var game = new TestGame();
        var detail = Detail(Package("stable.zip"));
        var installer = new SiteInstaller(new AdofaiToolsClient("https://example.invalid", null), game.Mods());
        var result = await installer.InstallAsync(detail, detail.Versions[0].Files[0], "2.0",
            ct: TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Contains("版本", result.Message);
        Assert.Empty(game.Mods().Scan());
    }

    [Fact]
    public void RemoteDetailCanRequireExplicitVersionSelection()
    {
        var mod = new RemoteMod("test", "mod", "mod", "Mod", null, null, null, [], null, null, 0, 0, null, null, ModLoader.Umm);
        var detail = new RemoteModDetail(mod, null,
            [new("0023", null, null, false, [], null), new("0022", null, null, false, [], null)],
            AllowDefaultVersion: false);
        Assert.Null(detail.FindVersion());
        Assert.Null(RemoteCatalog.ToDetail(detail, "0023").FindVersion());
        Assert.Equal("0023", RemoteCatalog.ToDetail(detail).FindVersion("0023")?.VersionId);
        Assert.Equal("0023", detail.FindVersion("0023")?.VersionId);
        detail = detail with { AllowDefaultVersion = true };
        Assert.Equal("0023", detail.FindVersion()?.VersionId);
    }

    [Theory]
    [InlineData(true, "2.0")]
    [InlineData(false, null)]
    public void GitHubFallbackCarriesOnlyAnAvailableSiteUpdate(bool available, string? expected)
    {
        var gitHub = new UpdateCheckResult { UpdateAvailable = true, RemoteVersion = "3.0" };
        var site = new UpdateCheckResult { UpdateAvailable = available, SiteSlug = "example", RemoteVersion = "2.0" };
        var result = UpdateCenter.Combine(gitHub, site, null);
        Assert.Equal("3.0", result.RemoteVersion);
        Assert.Equal(available, result.HasSiteFallback);
        Assert.Equal(expected, result.SiteVersion);
    }
}
