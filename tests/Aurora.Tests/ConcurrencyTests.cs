using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.Http;
using AdofaiModManager.Services;
using AdofaiModManager.Services.Sources;
using Xunit;

namespace AdofaiModManager.Tests;

/// <summary>F13：同一时间只允许一个修改 Mods 目录的操作。</summary>
public sealed class ConcurrencyTests
{
    [Fact]
    public async Task CancellationAfterResponseHeaders_LeavesModIntactAndReleasesGate()
    {
        using var game = new TestGame();
        game.AddMod("Demo", "Demo", "1.0");
        var zip = game.MakeZip("Demo", "2.0");
        using var server = new SlowServer(File.ReadAllBytes(zip));
        server.Release();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var service = game.Mods();
        var result = await service.InstallFromUrlAsync(server.Url, ct: cancel.Token, validateResponse: _ =>
        {
            cancel.Cancel();
            return null;
        });

        Assert.False(result.Success);
        Assert.Contains("已取消", result.Message);
        Assert.Equal("1.0", Assert.Single(service.Scan()).Version);
        Assert.False(CriticalWork.IsActive);
        Assert.True(service.InstallFromZip(zip).Success);
    }

    [Fact]
    public void SamePackageOnDifferentSites_HasSeparateCacheEntries()
    {
        const string package = "Demo-2.0-1";
        var first = SiteInstaller.CacheKey("https://one.example/api", package);
        Assert.NotEqual(first, SiteInstaller.CacheKey("https://two.example/api", package));
        Assert.NotEqual(first, SiteInstaller.CacheKey("https://one.example/api", "Demo-2.0-2"));
        Assert.Equal(ApiCache.Key("site", "https://one.example/api", package), first);
    }

    [Fact]
    public void UnverifiedSitePackagesNeverReuseTheLegacyCache()
    {
        const string site = "https://one.example/api";
        const string package = "Demo-2.0-1";
        var proton = SiteInstaller.CacheKeys(site, package, "windows", null);
        var verified = SiteInstaller.CacheKeys(site, package, "windows", new string('a', 64));
        var siteKey = SiteInstaller.CacheKey(site, package);
        Assert.Null(proton.Legacy);
        Assert.Equal(verified.Current, proton.Current);
        Assert.NotEqual(proton.Current, SiteInstaller.CacheKeys("https://two.example/api", package, "windows", null).Current);
        if (OperatingSystem.IsLinux())
        {
            var native = SiteInstaller.CacheKeys(site, package, "linux", " ");
            Assert.Null(native.Legacy);
            Assert.NotEqual(native.Current, proton.Current);
            Assert.NotEqual(siteKey, native.Current);
            Assert.NotEqual(siteKey, proton.Current);
            Assert.Equal(siteKey, verified.Legacy);
        }
        else
        {
            Assert.Equal(siteKey, proton.Current);
            Assert.Equal(package, verified.Legacy);
        }
    }

    [Theory]
    [InlineData("Demo.zip", "Demo_ML.zip", true)]
    [InlineData("watermelon.zip", "watermelon-1.zip", true)]
    [InlineData("download", "Demo_ML.zip", false)]
    [InlineData("Demo_melon.zip", "Demo.zip", false)]
    public void PreferActualArchiveName(string name, string fallback, bool accepted)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.org/" + name);
        using var response = new HttpResponseMessage { RequestMessage = request };
        response.Content.Headers.ContentType = new("application/zip");
        Assert.Equal(accepted, RemoteInstaller.Validate(response, fallback, "测试") == null);
    }

    /// <summary>本地起一个"很慢"的下载服务器：收到请求后等一会儿才返回 zip，用来让第一个安装一直占着锁。</summary>
    private sealed class SlowServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SlowServer(byte[] body, string? mediaType = null, string? attachment = null)
        {
            var port = FreePort();
            Url = $"http://127.0.0.1:{port}/mod.zip";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();

            _ = Task.Run(async () =>
            {
                var context = await _listener.GetContextAsync();
                await _release.Task;
                if (mediaType != null) context.Response.ContentType = mediaType;
                if (attachment != null) context.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{attachment}\"";
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            });
        }

        public string Url { get; }

        /// <summary>让服务器把内容发出去，第一个安装就能继续。</summary>
        public void Release() => _release.TrySetResult();

        public void Dispose()
        {
            Release();
            _listener.Close();
        }

        private static int FreePort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }
    }

    [Theory]
    [InlineData("application/zip", "Demo.zip", true)]
    [InlineData("text/html", "Demo.zip", false)]
    [InlineData("application/octet-stream", "Demo_ML_win.zip", false)]
    public async Task ValidateActualResponseBeforeInstalling(string mediaType, string file, bool accepted)
    {
        using var game = new TestGame();
        var folder = game.AddMod("Demo", "Demo", "1.0", ("preset.txt", "keep"));
        using var server = new SlowServer(File.ReadAllBytes(game.MakeZip("Demo", "2.0")), mediaType, file);
        server.Release();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var result = await game.Mods().InstallFromUrlAsync(server.Url, expectedId: "Demo", ct: timeout.Token,
            validateResponse: response => RemoteInstaller.Validate(response, "Demo.zip", "测试来源"));
        Assert.Equal(accepted, result.Success);
        Assert.Equal(accepted ? "2.0" : "1.0", Assert.Single(game.Mods().Scan()).Version);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(folder, "preset.txt")));
        if (!accepted) Assert.Contains(mediaType == "text/html" ? "压缩包" : "MelonLoader", result.Message);
    }

    [Fact]
    public async Task SecondOperation_RefusedWhileInstallRunning_AllowedAfterwards()
    {
        using var game = new TestGame();
        game.AddMod("Foo", "Foo", "1.0");
        using var server = new SlowServer(File.ReadAllBytes(game.MakeZip("Baz", "1.0")));

        var service = game.Mods();
        var first = service.InstallFromUrlAsync(server.Url, ct: TestContext.Current.CancellationToken);
        await Task.Delay(200, TestContext.Current.CancellationToken); // 让第一个安装先拿到锁、开始下载

        var foo = service.Scan().Single(m => m.Id == "Foo");

        var secondZip = game.Mods().InstallFromZip(game.MakeZip("Qux", "1.0"));
        var secondUrl = await game.Mods().InstallFromUrlAsync(server.Url, ct: TestContext.Current.CancellationToken);
        var uninstall = service.Uninstall(foo);
        var toggle = service.SetEnabled(foo, false);

        Assert.False(secondZip.Success);
        Assert.Contains("正在进行", secondZip.Message);
        Assert.False(secondUrl.Success);
        Assert.False(uninstall.Success);
        Assert.False(toggle.Success);
        Assert.True(Directory.Exists(Path.Combine(game.ModsPath, "Foo")));

        server.Release();
        var done = await first;

        Assert.True(done.Success, done.Message);
        Assert.True(Directory.Exists(Path.Combine(game.ModsPath, "Baz")));
        Assert.True(game.Mods().InstallFromZip(game.MakeZip("Qux", "1.0")).Success);
    }

    /// <summary>安装进行中扫描列表：不能清理正在使用的临时目录（拿不到锁就跳过这次清理）。</summary>
    [Fact]
    public async Task Scan_DuringInstall_DoesNotTouchTempFolders()
    {
        using var game = new TestGame();
        using var server = new SlowServer(File.ReadAllBytes(game.MakeZip("Baz", "1.0")));
        var inUse = Path.Combine(game.ModsPath, ".aurora-new-inuse");
        Directory.CreateDirectory(inUse);

        var install = game.Mods().InstallFromUrlAsync(server.Url, ct: TestContext.Current.CancellationToken);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        game.Mods().Scan();
        Assert.True(Directory.Exists(inUse));

        server.Release();
        Assert.True((await install).Success);

        // 操作结束后，下一次扫描照常清理
        game.Mods().Scan();
        Assert.False(Directory.Exists(inUse));
    }
}
