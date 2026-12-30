using System.IO;
using System.IO.Compression;
using AdofaiModManager.Services;
using Xunit;

namespace AdofaiModManager.Tests;

public sealed class LocalPackageTests
{
    private static string Bundled => Path.Combine(AppContext.BaseDirectory, "Resources", "UmmLoader");

    /// <summary>用内置内核按官方目录结构打一个 UMM 包。</summary>
    private static string KernelZip(TestGame game, string root = "UnityModManagerInstaller/", bool proxy = true, string? extra = null)
    {
        var path = Path.Combine(game.Root, Guid.NewGuid().ToString("N") + ".zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        zip.CreateEntryFromFile(Path.Combine(Bundled, "UnityModManager.dll"), root + "UnityModManager.dll");
        if (proxy) zip.CreateEntryFromFile(Path.Combine(Bundled, "winhttp_x64.dll"), root + "winhttp_x64.dll");
        if (extra != null)
        {
            using var writer = new StreamWriter(zip.CreateEntry(extra).Open());
            writer.Write("""{"Id":"Demo","Version":"1.0"}""");
        }
        return path;
    }

    [Theory]
    [InlineData("UnityModManagerInstaller/")]
    [InlineData("")]
    [InlineData(@"改名后的目录\")]
    public void OfficialLayout_RecognizedAsKernel(string root)
    {
        using var game = new TestGame();
        var package = LocalPackage.Inspect(KernelZip(game, root));
        Assert.Equal(LocalPackageKind.Kernel, package.Kind);
        using var info = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(Bundled, "kernel.json")));
        Assert.Equal(info.RootElement.GetProperty("version").GetString(), package.Version);
    }

    [Fact]
    public void ModIsRecognized_EvenWhenItShipsLoaderFiles()
    {
        using var game = new TestGame();
        var plain = LocalPackage.Inspect(game.MakeZip("Foo", "1.2"));
        Assert.Equal((LocalPackageKind.Mod, "Foo", "1.2"), (plain.Kind, plain.Id, plain.Version));
        Assert.Equal(LocalPackageKind.Mod, LocalPackage.Inspect(KernelZip(game, extra: "Demo/Info.json")).Kind);
    }

    [Fact]
    public void IncompleteOrBrokenFiles_AreInvalid()
    {
        using var game = new TestGame();
        Assert.Equal(LocalPackageKind.Invalid, LocalPackage.Inspect(KernelZip(game, proxy: false)).Kind);
        var broken = Path.Combine(game.Root, "broken.zip");
        File.WriteAllText(broken, "not a zip");
        Assert.Equal(LocalPackageKind.Invalid, LocalPackage.Inspect(broken).Kind);
        Assert.Equal(LocalPackageKind.Invalid, LocalPackage.Inspect(Path.Combine(game.Root, "missing.zip")).Kind);
        var fake = Path.Combine(game.Root, "fake.zip");
        using (var zip = ZipFile.Open(fake, ZipArchiveMode.Create))
            foreach (var name in new[] { "UnityModManager.dll", "winhttp_x64.dll" })
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write("fake");
            }
        Assert.Equal(LocalPackageKind.Invalid, LocalPackage.Inspect(fake).Kind);
    }

    [Fact]
    public void Judge_TrustsOnlyMatchingHash()
    {
        var official = KernelVerifier.BuiltIn.Single(h => h.Version == "0.34.2").Sha256;
        var other = new string('a', 64);
        Assert.Equal(KernelTrust.Official, KernelVerifier.Judge("0.34.2", official.ToUpperInvariant(), KernelVerifier.BuiltIn, true).Trust);
        Assert.Equal(KernelTrust.Mismatch, KernelVerifier.Judge("0.34.2.0", other, KernelVerifier.BuiltIn, true).Trust);
        Assert.Equal(KernelTrust.Unknown, KernelVerifier.Judge("9.9.9", other, KernelVerifier.BuiltIn, false).Trust);
        Assert.Equal(KernelTrust.Official, KernelVerifier.Judge("9.9.9", other, [new(null, other, "GitHub")], true).Trust);
    }

    /// <summary>资源站和作者的记录不一致时，以作者发布的为准。</summary>
    [Theory]
    [InlineData("author", "Official")]
    [InlineData("site", "Conflict")]
    [InlineData("other", "Mismatch")]
    public void Judge_AuthorWinsWhenSourcesDisagree(string file, string expected)
    {
        KernelHash[] hashes = [new("1.0", "site", "ATL", FromAuthor: false), new("1.0", "author", "GitHub")];
        var verdict = KernelVerifier.Judge("1.0", file, hashes, true);
        Assert.Equal(expected, verdict.Trust.ToString());
        Assert.Equal(file == "author", verdict.Confirmation.Contains("官方原版"));
    }

    /// <summary>资源站还没收录新版不影响核对；作者没有发布记录时，资源站的记录仍然有效。</summary>
    [Fact]
    public void Judge_OneSourceMissingVersion_UsesTheOther()
    {
        KernelHash[] hashes = [new("1.0", "old", "ATL", FromAuthor: false), new("2.0", "new", "GitHub")];
        Assert.Equal(KernelTrust.Official, KernelVerifier.Judge("2.0", "new", hashes, true).Trust);
        var site = KernelVerifier.Judge("1.0", "old", hashes, true);
        Assert.Equal(KernelTrust.Official, site.Trust);
        Assert.DoesNotContain("官方原版", site.Confirmation);
    }

    /// <summary>内置内核必须和它标明的官方版本一致，避免升级时漏换文件。</summary>
    [Fact]
    public void BundledKernel_MatchesDeclaredVersion()
    {
        using var info = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(Bundled, "kernel.json")));
        var assembly = System.Reflection.AssemblyName.GetAssemblyName(Path.Combine(Bundled, "UnityModManager.dll"));
        Assert.Equal(0, KernelService.CompareVersions(info.RootElement.GetProperty("version").GetString(), assembly.Version!.ToString()));
        Assert.Contains(KernelVerifier.BuiltIn, h => KernelService.CompareVersions(h.Version, assembly.Version.ToString()) == 0);
    }

    [Fact]
    public void Releases_IgnoreOtherUploadersAndRollingTagVersion()
    {
        const string json = """
            [{"tag_name":"0.34.2","assets":[
               {"digest":"sha256:aa","uploader":{"login":"newman55"}},
               {"digest":"sha256:bb","uploader":{"login":"someone"}},
               {"digest":null,"uploader":{"login":"newman55"}}]},
             {"tag_name":"latest","assets":[{"digest":"sha256:cc","uploader":{"login":"newman55"}}]}]
            """;
        Assert.Equal([("0.34.2", "aa"), (null, "cc")], KernelVerifier.ParseReleases(json).Select(h => (h.Version, h.Sha256)));
    }

    /// <summary>核对之后文件被替换：导入时的哈希对不上，不能部署。</summary>
    [Fact]
    public async Task FileReplacedAfterVerification_IsRejected()
    {
        using var game = new TestGame();
        var zip = KernelZip(game);
        var sha256 = ModService.ComputeSha256(zip);
        File.Copy(KernelZip(game, root: "other/"), zip, true);
        var kernels = new KernelService(new LoaderService(game.Root), Path.Combine(game.Root, "kernels"));
        var (kernel, _) = await kernels.ImportAsync(zip, ct: TestContext.Current.CancellationToken, allowLocalFile: true, sha256: sha256);
        Assert.Null(kernel);
    }
}
