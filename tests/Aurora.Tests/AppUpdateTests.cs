using System.IO;
using System.IO.Compression;
using AdofaiModManager.Models;
using AdofaiModManager.Services;
using Xunit;

namespace AdofaiModManager.Tests;

public class AppUpdateTests
{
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
        var combined = new ToolVersionFile { Name = "Aurora-1.0-all.zip" };
        var portable = new ToolVersionFile { Name = "Aurora-v1.0-win-x64.zip" };
        var version = new ToolVersion { File = combined };
        Assert.Same(combined, AppUpdateService.SelectSiteFile(version, distribution));

        version.Files = [combined, portable];
        Assert.Same(distribution == AppDistribution.Portable ? portable : combined,
            AppUpdateService.SelectSiteFile(version, distribution));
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
