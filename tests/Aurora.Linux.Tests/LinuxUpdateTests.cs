using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using AdofaiModManager.Linux;
using AdofaiModManager.Services;
using Xunit;

namespace AdofaiModManager.Tests;

public sealed class LinuxUpdateTests : IDisposable
{
    private const string Name = "Aurora-95.1.2.3-linux-x64.tar.gz";
    private const string Sums = "SHA256SUMS.txt";
    private const string Download = "https://github.com/lishangi688/adofai-aurora/releases/download/v95.1.2.3/";
    private static readonly byte[] Package = "test archive"u8.ToArray();
    private static readonly string Hash = Convert.ToHexStringLower(SHA256.HashData(Package));
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("aurora-update-");
    private readonly CancellationToken _token = TestContext.Current.CancellationToken;

    public void Dispose() => _root.Delete(true);

    private static object Release(string tag, string asset, bool draft = false, bool prerelease = false, bool sums = true) =>
        new
        {
            tag_name = tag, draft, prerelease,
            assets = (sums ? new[] { asset, Sums } : [asset]).Select(name => new { name }),
        };

    private static readonly object[] Unsupported =
    [
        Release("v99.0.0", "Aurora-99.0.0-win-x64.zip"),
        Release("v98.0.0", "Aurora-98.0.0-linux-x64.tar.gz", prerelease: true),
        Release("v97.0.0", "Aurora-97.0.0-linux-x64.tar.gz", draft: true),
        Release("v96.0.0", "Aurora-96.0.0-linux-x64.tar.gz", sums: false),
        Release("v96.0/../9", "Aurora-96.0/../9-linux-x64.tar.gz"),
        Release("v0.0.1", "Aurora-0.0.1-linux-x64.tar.gz"),
    ];

    private sealed class Releases(object[] items, string sums) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpContent content = request.RequestUri?.AbsoluteUri switch
            {
                "https://api.github.com/repos/lishangi688/adofai-aurora/releases?per_page=100" =>
                    new StringContent(JsonSerializer.Serialize(items)),
                Download + Sums => new StringContent(sums),
                Download + Name => new ByteArrayContent(Package),
                _ => throw new InvalidOperationException("意外请求：" + request.RequestUri)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    [Fact]
    public async Task IgnoresWindowsDraftPrereleaseInvalidAndOlderAssets()
    {
        using var client = new HttpClient(new Releases(Unsupported, ""));
        Assert.Null(await LinuxUpdates.CheckAsync(client, _token));
    }

    [Fact]
    public async Task SelectsNewestSupportedReleaseAndNeverOverwritesPriorDownload()
    {
        object[] releases = [.. Unsupported, Release("v95.1.2.3", Name), Release("v94.0.0", "Aurora-94.0.0-linux-x64.tar.gz")];
        using var client = new HttpClient(new Releases(releases, $"{Hash}  other.zip\r\n{Hash} *{Name}\r\n"));
        var info = await LinuxUpdates.CheckAsync(client, _token);
        Assert.NotNull(info);
        Assert.Equal("95.1.2.3", info.Version);
        Assert.Equal(Name, info.FileName);
        Assert.Equal(Download + Name, info.DownloadUrl);
        Assert.Equal(Hash, info.Sha256);

        var first = await LinuxUpdates.DownloadAsync(client, info, _root.FullName, _token);
        Assert.Equal(Path.Combine(_root.FullName, Name), first);
        File.WriteAllText(first, "existing");
        var next = await LinuxUpdates.DownloadAsync(client, info, _root.FullName, _token);
        Assert.Equal(_root.FullName, Path.GetDirectoryName(next));
        Assert.Equal(Package, File.ReadAllBytes(next));
        Assert.Equal("existing", File.ReadAllText(first));
        Assert.Equal(2, _root.GetFiles().Length);
    }

    [Fact]
    public async Task RejectsUnrelatedAmbiguousOrMalformedHash()
    {
        foreach (var sums in new[] { $"{Hash}  other.zip", $"{Hash}  {Name}\n{Hash}  {Name}", $"bad  {Name}" })
        {
            using var client = new HttpClient(new Releases([Release("v95.1.2.3", Name)], sums));
            await Assert.ThrowsAsync<InvalidDataException>(() => LinuxUpdates.CheckAsync(client, _token));
        }
    }

    [Fact]
    public async Task WrongHashOrUntrustedMetadataLeavesNoFilesBehind()
    {
        using var client = new HttpClient(new Releases([], ""));
        var info = new AppUpdateInfo("95.1.2.3", "GitHub", AppUpdateService.ReleasesPageUrl,
            DownloadUrl: Download + Name, FileName: Name, Sha256: Hash);
        foreach (var invalid in new[]
        {
            info with { Sha256 = new string('a', 64) },
            info with { Sha256 = null },
            info with { FileName = "../" + Name },
            info with { DownloadUrl = "https://example.com/" + Name },
        })
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                LinuxUpdates.DownloadAsync(client, invalid, _root.FullName, _token));
        Assert.Empty(_root.GetFiles());
    }
}
