using System.IO;
using System.Xml.Linq;
using AdofaiModManager.Models;
using AdofaiModManager.Services;
using AdofaiModManager.Views.Dialogs;
using Xunit;

namespace AdofaiModManager.Tests;

/// <summary>F8：Params.xml 损坏时先备份再重建；写入是原子的。</summary>
public sealed class ParamsTests
{
    [Fact]
    public void BrokenParams_BackedUpAndUserTold()
    {
        using var game = new TestGame();
        game.AddMod("Foo", "Foo", "1.0");
        var service = game.Mods();
        Directory.CreateDirectory(service.LoaderPath);
        var paramsPath = Path.Combine(service.LoaderPath, "Params.xml");
        const string broken = "<Param><ModParams><Mod Id=\"Bar\" Enabled=\"false\"";
        File.WriteAllText(paramsPath, broken);

        var mod = Assert.Single(service.Scan());
        var result = service.SetEnabled(mod, false);

        Assert.True(result.Success, result.Message);
        Assert.Contains("Params.xml.broken", result.Message);
        Assert.Equal(broken, File.ReadAllText(paramsPath + ".broken"));

        var saved = XDocument.Load(paramsPath);
        Assert.Contains(saved.Descendants("Mod"), m => (string?)m.Attribute("Id") == "Foo" && (string?)m.Attribute("Enabled") == "false");
        Assert.Empty(Directory.GetFiles(service.LoaderPath, "*.tmp"));
    }

    [Fact]
    public void ValidParams_OtherEntriesKept_NoWarning()
    {
        using var game = new TestGame();
        game.AddMod("Foo", "Foo", "1.0");
        var service = game.Mods();
        Directory.CreateDirectory(service.LoaderPath);
        var paramsPath = Path.Combine(service.LoaderPath, "Params.xml");
        File.WriteAllText(paramsPath, "<Param ShortcutKeyId=\"2\"><ModParams><Mod Id=\"Bar\" Enabled=\"false\" /></ModParams></Param>");

        var result = service.SetEnabled(Assert.Single(service.Scan()), false);

        Assert.True(result.Success);
        Assert.DoesNotContain("broken", result.Message);
        Assert.False(File.Exists(paramsPath + ".broken"));

        var root = XDocument.Load(paramsPath).Root!;
        Assert.Equal("2", (string?)root.Attribute("ShortcutKeyId"));
        Assert.Contains(root.Descendants("Mod"), m => (string?)m.Attribute("Id") == "Bar");
    }
}

/// <summary>F2：游戏目录 / Steam 库路径统一分隔符。</summary>
public sealed class GamePathTests
{
    [Theory]
    [InlineData(@"c:/program files (x86)/steam\steamapps\common\A Dance of Fire and Ice", @"c:\program files (x86)\steam\steamapps\common\A Dance of Fire and Ice")]
    [InlineData("D:/SteamLibrary/steamapps/common/A Dance of Fire and Ice", @"D:\SteamLibrary\steamapps\common\A Dance of Fire and Ice")]
    [InlineData(" D:/Games/ADOFAI/ ", @"D:\Games\ADOFAI")]
    [InlineData(@"D:\Games\ADOFAI\\", @"D:\Games\ADOFAI")]
    [InlineData(@"D:\", @"D:\")]
    [InlineData("D:", "D:")]
    [InlineData("", "")]
    public void NormalizePath(string input, string expected) =>
        Assert.Equal(expected, SteamGameLocator.NormalizePath(input));

    /// <summary>注册表 SteamPath 的正斜杠写法和硬编码的默认目录，规范化后必须能去重。</summary>
    [Fact]
    public void RegistryStyleAndDefaultPath_NormalizeToSameLibrary() =>
        Assert.Equal(
            SteamGameLocator.NormalizePath(@"C:\Program Files (x86)\Steam"),
            SteamGameLocator.NormalizePath("c:/program files (x86)/steam"),
            StringComparer.OrdinalIgnoreCase);
}

/// <summary>F5：外部链接白名单。</summary>
public sealed class ExternalLinksTests
{
    [Theory]
    [InlineData("https://github.com/lishangi688/adofai-aurora")]
    [InlineData("http://example.com/a")]
    [InlineData("mailto:someone@example.com")]
    public void WebLinks_Allowed(string url) => Assert.True(ExternalLinks.IsAllowed(url));

    [Theory]
    [InlineData(@"file://\\host\share\x.exe")]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("search-ms:query=x&crumb=location:\\\\host\\share")]
    [InlineData("ms-msdt:/id PCWDiagnostic")]
    [InlineData(@"C:\Windows")]
    [InlineData("relative/path")]
    [InlineData("")]
    public void OtherSchemes_Blocked(string url) => Assert.False(ExternalLinks.IsAllowed(url));

    [Fact]
    public void Open_BlockedScheme_Throws() =>
        Assert.Throws<InvalidOperationException>(() => ExternalLinks.Open("search-ms:query=x"));
}

    /// <summary>多文件更新：去掉版本号后，AETC 基础包 / 完整包在下一版本仍能匹配。</summary>
    public sealed class ModFileVariantTests
    {
        [Fact]
        public void VariantKey_KeepsFullSuffixAcrossVersions()
        {
            var oldKey = ModFileChoiceDialog.VariantKey("AETC-1.1.1-Full.zip", "1.1.1");
            var newKey = ModFileChoiceDialog.VariantKey("AETC-1.1.2-Full.zip", "1.1.2");

            Assert.Equal(oldKey, newKey, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("Full", newKey, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void VariantKey_DoesNotChangeNamesWithoutVersion() =>
            Assert.Equal("AETC-Full.zip", ModFileChoiceDialog.VariantKey("AETC-Full.zip", null));
    }

    /// <summary>界面显示内核版本：四段且末段为 0 时去掉末段（0.33.3.0 → 0.33.3）。</summary>
    public sealed class KernelVersionDisplayTests
    {
        [Theory]
        [InlineData("0.33.3.0", "0.33.3")]
        [InlineData("0.33.4.0", "0.33.4")]
        [InlineData("0.33.4", "0.33.4")]
        [InlineData("0.33", "0.33")]
        [InlineData("0.32.5.1", "0.32.5.1")]
        [InlineData("", "")]
        public void ToDisplayVersion_TrimsOnlyTrailingZeroSegment(string input, string expected) =>
            Assert.Equal(expected, KernelService.ToDisplayVersion(input));
    }

    /// <summary>内核推荐版本：优先用站点标注的「最新版本」，没有标注才取版本号最高的。</summary>
    public sealed class KernelRecommendedVersionTests
    {
        private static ToolDetail Detail(string? declared, params string[] versions) => new()
        {
            Versions = versions.Select(v => new ToolVersion { VersionId = v }).ToList(),
            LatestVersion = declared is null ? null : new ToolLatestVersion { VersionId = declared },
        };

        [Fact]
        public void DeclaredLatest_WinsOverHigherVersionNumber()
        {
            // 0.34.0 有问题时，站长会把 0.33.3 标为最新
            var detail = Detail("0.33.3", "0.34.0", "0.33.3", "0.32.5");

            Assert.Equal("0.33.3", KernelBootstrapper.PickRecommendedVersion(detail)?.VersionId);
        }

        [Fact]
        public void NoDeclaredLatest_FallsBackToHighestVersion()
        {
            var detail = Detail(null, "0.33.3", "0.34.0", "0.32.5");

            Assert.Equal("0.34.0", KernelBootstrapper.PickRecommendedVersion(detail)?.VersionId);
        }

        [Fact]
        public void DeclaredVersionMissing_FallsBackToHighestVersion()
        {
            var detail = Detail("0.35.0", "0.33.3", "0.34.0");

            Assert.Equal("0.34.0", KernelBootstrapper.PickRecommendedVersion(detail)?.VersionId);
        }

        [Fact]
        public void NoVersions_ReturnsNull()
        {
            Assert.Null(KernelBootstrapper.PickRecommendedVersion(Detail("0.33.3")));
        }
    }
