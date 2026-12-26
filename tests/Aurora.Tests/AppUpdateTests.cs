using System.IO;
using System.IO.Compression;
using System.Text.Json;
using AdofaiModManager.Models;
using AdofaiModManager.Services;
using Xunit;

namespace AdofaiModManager.Tests;

public class AppUpdateTests
{
    [Fact]
    public void ExistingSettingsPreferSiteAndChangingPreferenceKeepsSourceSwitches()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("""{"CheckGitHubUpdates":false,"DisabledSources":["modrift"]}""")!;
        Assert.False(settings.PreferGitHubForAppUpdates);
        settings.PreferGitHubForAppUpdates = true;
        var saved = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;
        Assert.True(saved.PreferGitHubForAppUpdates);
        Assert.False(saved.CheckGitHubUpdates);
        Assert.Equal("modrift", Assert.Single(saved.DisabledSources));
    }

    private static AppUpdateService.SiteUpdate Site(string version) => new(
        new AppUpdateInfo(version, "ADOFAITools", "https://www.adofaitools.top"),
        new ToolVersionFile { Id = "file-id", Name = $"Aurora-{version}-all.zip", Sha256 = "site-hash" });

    [Theory]
    [InlineData("1.2", "1.2", false, false)]
    [InlineData("1.2", "1.2", true, true)]
    [InlineData("1.2", "1.2.0", true, true)]
    [InlineData("1.10", "1.9", false, true)]
    [InlineData("1.9", "1.10", true, false)]
    [InlineData(null, "1.2", true, false)]
    public async Task NewestVersionWinsThenDownloadPreference(string? ghVersion, string siteVersion,
        bool preferGitHub, bool expectGitHub)
    {
        var github = ghVersion is null ? null : new AppUpdateInfo(ghVersion, "GitHub", "release",
            InstallerUrl: "https://example.org/Setup.exe");
        var requests = new List<string>();
        var result = await AppUpdateService.SelectDownloadAsync(github, Site(siteVersion), AppDistribution.Installed,
            preferGitHub, id =>
            {
                requests.Add(id);
                return Task.FromResult(new DownloadIntent { Url = "https://example.org/signed" });
            }, TestContext.Current.CancellationToken);
        if (expectGitHub)
        {
            Assert.Empty(requests);
            Assert.Same(github, result);
            Assert.Null(result.Sha256);
            Assert.False(result.IsCombinedPackage);
        }
        else
        {
            Assert.Equal("file-id", Assert.Single(requests));
            Assert.Equal(siteVersion, result.Version);
            Assert.Equal("ADOFAITools", result.SourceLabel);
            Assert.Equal("site-hash", result.Sha256);
            Assert.Equal($"Aurora-{siteVersion}-all.zip", result.FileName);
            Assert.True(result.IsCombinedPackage);
            Assert.Equal("https://example.org/signed", result.UrlFor(AppDistribution.Installed));
        }
    }

    [Theory]
    [InlineData("1.2", true)]
    [InlineData("1.1", false)]
    public async Task MissingSiteLinkOnlyFallsBackToMatchingGitHubVersion(string ghVersion, bool fallback)
    {
        var github = new AppUpdateInfo(ghVersion, "GitHub", "release", PortableUrl: "https://example.org/app.zip");
        var site = Site("1.2");
        var result = await AppUpdateService.SelectDownloadAsync(github, site, AppDistribution.Portable, false,
            _ => Task.FromResult(new DownloadIntent { Url = "file:///invalid" }), TestContext.Current.CancellationToken);
        Assert.Same(fallback ? github : site.Info, result);
    }

    [Fact]
    public async Task FailedSiteIntentUsesSameVersionGitHubFile()
    {
        var github = new AppUpdateInfo("1.2", "GitHub", "release", InstallerUrl: "https://example.org/setup.exe");
        var result = await AppUpdateService.SelectDownloadAsync(github, Site("1.2"), AppDistribution.Installed, false,
            _ => throw new TimeoutException(), TestContext.Current.CancellationToken);
        Assert.Same(github, result);
    }

    [Fact]
    public async Task GitHubWithOnlyInstallerUsesPortableSiteAlternative()
    {
        var github = new AppUpdateInfo("1.2", "GitHub", "release", InstallerUrl: "https://example.org/setup.exe");
        var result = await AppUpdateService.SelectDownloadAsync(github, Site("1.2"), AppDistribution.Portable, true,
            _ => Task.FromResult(new DownloadIntent { Url = "https://example.org/combined" }), TestContext.Current.CancellationToken);
        Assert.Equal("https://example.org/combined", result.UrlFor(AppDistribution.Portable));
        Assert.Equal("ADOFAITools", result.SourceLabel);
    }

    [Theory]
    [InlineData(AppDistribution.Installed, "Aurora-v1.2-win-x64.zip")]
    [InlineData(AppDistribution.Installed, "Aurora-driver-setup.zip")]
    [InlineData(AppDistribution.Installed, "Aurora-extra-installer.zip")]
    [InlineData(AppDistribution.Portable, "Aurora-Setup-1.2.exe")]
    [InlineData(AppDistribution.Portable, "Aurora-Setup-1.2-win-x64.zip")]
    [InlineData(AppDistribution.Portable, "Aurora-Installer-1.2.zip")]
    [InlineData(AppDistribution.Portable, "Aurora-symbols.zip")]
    [InlineData(AppDistribution.Portable, "Helper-win-x64.zip")]
    [InlineData(AppDistribution.Portable, "SHA256SUMS.txt")]
    public void WrongPackageIsNotADownloadCandidate(AppDistribution distribution, string name) =>
        Assert.Null(AppUpdateService.SelectSiteFile(new ToolVersion { File = new() { Id = "valid", Name = name } }, distribution));

    [Fact]
    public async Task SignedLinkCannotChangeCombinedPackageIntoExecutable()
    {
        var result = await AppUpdateService.SelectDownloadAsync(null, Site("1.2"), AppDistribution.Installed, false,
            _ => Task.FromResult(new DownloadIntent { Url = "https://example.org/Setup.exe", FileName = "Setup.exe" }),
            TestContext.Current.CancellationToken);
        Assert.Equal("Aurora-1.2-all.zip", AppSelfUpdater.ResolveFileName(result, result.DownloadUrl!, true));
    }

    [Theory]
    [InlineData("Aurora-Setup-1.2.exe", false)]
    [InlineData("createdump.exe", false)]
    [InlineData("Aurora-helper.exe", false)]
    [InlineData("tools/Aurora.exe", false)]
    [InlineData("AdofaiModManager.exe", true)]
    public void PortablePackageRequiresKnownRootExecutable(string entry, bool accepted)
    {
        using var temp = new TestGame();
        var package = Path.Combine(temp.Root, "update.zip");
        using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(zip.CreateEntry(entry).Open());
            writer.Write("test");
        }
        Assert.Equal(accepted, AppSelfUpdater.ExtractPackage(package, Path.Combine(temp.Root, "payload"), out _, out _));
    }

    [Fact]
    public void SetupArchiveUsesOnlyKnownInstallerAtRoot()
    {
        using var temp = new TestGame();
        var package = Path.Combine(temp.Root, "update.zip");
        using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
        {
            zip.CreateEntry("tools/Aurora-Setup-1.2.exe");
            zip.CreateEntry("DriverSetup.exe");
            zip.CreateEntry("Aurora-Installer-1.2.exe");
        }
        Assert.False(AppSelfUpdater.ExtractPackage(package, Path.Combine(temp.Root, "payload"), out _, out var setup));
        Assert.Equal("Aurora-Installer-1.2.exe", Path.GetFileName(setup));
    }

    [Fact]
    public async Task InvalidPortablePackageReleasesGateAndPreservesOriginal()
    {
        using var temp = new TestGame();
        var zip = temp.MakeZip("Demo", "1.0");
        var update = new AppUpdateInfo("1.0", "test", "", DownloadUrl: zip, IsLocalTestPackage: true);
        for (var i = 0; i < 2; i++)
        {
            var result = await AppSelfUpdater.ApplyAsync(update, AppDistribution.Portable, ct: TestContext.Current.CancellationToken);
            Assert.False(result.ShouldExit);
            Assert.Contains("没有找到程序文件", result.Message);
            Assert.True(File.Exists(zip));
        }
    }

    [Fact]
    public async Task CancellationDoesNotSwitchToAnotherDownload()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var github = new AppUpdateInfo("1.2", "GitHub", "release", PortableUrl: "https://example.org/app.zip");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AppUpdateService.SelectDownloadAsync(
            github, Site("1.2"), AppDistribution.Portable, false, _ =>
            {
                cancel.Cancel();
                return Task.FromCanceled<DownloadIntent>(cancel.Token);
            }, cancel.Token));
    }

    [Theory]
    [InlineData("0.2.0.0", "0.2.0")]
    [InlineData("0.1.13.6", "0.1.13.6")]
    [InlineData("1.0.0.5", "1.0.0.5")]
    [InlineData("0.1", "0.1")]
    public void DisplayVersionKeepsPatchAndNonZeroRevision(string assembly, string expected) =>
        Assert.Equal(expected, AppUpdateService.FormatVersion(new Version(assembly)));

    [Fact]
    public void SiteDownloadIntentRequiresNewerVersionAndUsesItsFiles()
    {
        var newest = new ToolVersion { VersionId = "0.1.13.10", File = new() { Name = "Aurora-0.1.13.10-all.zip" } };
        var detail = new ToolDetail { Versions = [new(), newest, new() { VersionId = "0.1.13.9" }] };
        Assert.Null(AppUpdateService.NewerSiteVersion(detail, "0.1.13.10"));
        Assert.Null(AppUpdateService.NewerSiteVersion(detail, "0.2.0"));
        Assert.Same(newest, AppUpdateService.NewerSiteVersion(detail, "0.1.13.9"));
    }

    [Theory]
    [InlineData(AppDistribution.Installed)]
    [InlineData(AppDistribution.Portable)]
    public void SiteFilesMatchDistributionAndSupportLegacyCombinedFile(AppDistribution distribution)
    {
        var combined = new ToolVersionFile { Id = "combined", Name = "Aurora-1.0-all.zip" };
        var portable = new ToolVersionFile { Id = "portable", Name = "Aurora-v1.0-win-x64.zip" };
        var version = new ToolVersion { File = combined };
        Assert.Same(combined, AppUpdateService.SelectSiteFile(version, distribution));

        version.Files = [combined, portable];
        Assert.Same(distribution == AppDistribution.Portable ? portable : combined,
            AppUpdateService.SelectSiteFile(version, distribution));

        version.Files = [new() { Name = portable.Name }, new() { Id = " ", Name = "Aurora-1.0-Setup.exe" }];
        Assert.Same(combined, AppUpdateService.SelectSiteFile(version, distribution));
        version.File = null;
        Assert.Null(AppUpdateService.SelectSiteFile(version, distribution));
        version.Files.Add(combined);
        Assert.Same(combined, AppUpdateService.SelectSiteFile(version, distribution));
    }

    [Theory]
    [InlineData(AppDistribution.Installed, "setup")]
    [InlineData(AppDistribution.Portable, "zip")]
    public void ReleaseUrlsMatchDistribution(AppDistribution distribution, string expected)
    {
        var info = new AppUpdateInfo("1.0", "GitHub", "release", PortableUrl: "zip", InstallerUrl: "setup");
        Assert.Equal(expected, info.UrlFor(distribution));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("portable/", false)]
    [InlineData("Aurora/", true)]
    [InlineData("Aurora\\", true)]
    public void ExtractsProgramSeparatelyFromSetup(string prefix, bool manifest)
    {
        using var temp = new TestGame();
        var package = Path.Combine(temp.Root, "update.zip");
        var payload = Path.Combine(temp.Root, "payload");
        using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
        {
            void Write(string name, string content)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(content);
            }
            Write(prefix + "Aurora.exe", "app");
            Write(prefix + "Resources/data", "data");
            if (prefix.Length > 0) Write("Aurora-Setup-1.0.exe", "setup");
            if (manifest) Write("update.json", """{"version":"1.0","portable":"Aurora"}""");
        }

        Assert.True(AppSelfUpdater.ExtractPackage(package, payload, out var version, out var setup));
        Assert.Equal(manifest ? "1.0" : null, version);
        Assert.Equal("app", File.ReadAllText(Path.Combine(payload, "Aurora.exe")));
        Assert.Equal("data", File.ReadAllText(Path.Combine(payload, "Resources", "data")));
        Assert.False(File.Exists(Path.Combine(payload, "update.json")));
        Assert.False(File.Exists(Path.Combine(payload, "Aurora-Setup-1.0.exe")));
        if (prefix.Length == 0) Assert.Null(setup);
        else Assert.Equal("setup", File.ReadAllText(Assert.IsType<string>(setup)));
    }
}
