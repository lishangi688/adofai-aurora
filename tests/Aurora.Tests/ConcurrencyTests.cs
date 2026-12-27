using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.Http;
using AdofaiModManager.Models;
using AdofaiModManager.Services;
using AdofaiModManager.Services.Sources;
using Xunit;

namespace AdofaiModManager.Tests;

/// <summary>F13：同一时间只允许一个修改 Mods 目录的操作。</summary>
public sealed class ConcurrencyTests
{
    [Fact]
    public async Task FirstCheckIsInvalidatedByChangedScanBeforeAnyResultExists()
    {
        var updates = new UpdateCenter();
        var old = new InstalledMod { Id = "Demo", Version = "1.0" };
        var invalidated = 0;
        updates.Invalidated += () => ++invalidated;
        var progress = new InlineProgress<ModCheckProgress>(_ =>
        {
            updates.DiscardStaleResults([new() { Id = "Demo", Version = "v1.0" }]);
            Assert.Equal(0, invalidated);
            updates.DiscardStaleResults([new() { Id = "Demo", Version = "3.0" }]);
            updates.DiscardStaleResults([]);
        });
        Assert.False(await updates.CheckAllAsync([old], progress, TestContext.Current.CancellationToken));
        Assert.Equal(1, invalidated);
        Assert.False(updates.HasChecked);
        Assert.Empty(updates.Results);
    }

    [Fact]
    public async Task CorruptManifestAfterIntentPreventsDownloadAndPreservesFolder()
    {
        using var game = new TestGame();
        var folder = game.AddMod("Demo", "Demo", "1.0", ("preset.txt", "keep"));
        var service = game.Mods();
        var update = service.ForUpdate(Assert.Single(service.Scan()), () => true);
        Assert.Null(update.ValidateUpdate());
        File.WriteAllText(Path.Combine(folder, "Info.json"), "{");
        var result = await update.InstallFromUrlAsync("invalid", ct: TestContext.Current.CancellationToken);
        Assert.False(result.CanRetryDownload);
        Assert.False(result.Success);
        Assert.Contains("重新检查", result.Message);
        Assert.Equal("keep", game.Read("Demo", "preset.txt"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingIntentBlocksAnotherPageAndReleasesOnErrorOrCancellation(bool cancel)
    {
        using var game = new TestGame();
        game.AddMod("Demo", "Demo", "1.0");
        var intent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task ResolveAsync()
        {
            using var operation = AppServices.TryBeginModOperation();
            Assert.NotNull(operation);
            await intent.Task;
        }

        var pending = ResolveAsync();
        Assert.True(AppServices.InstanceBusy);
        Assert.False(CriticalWork.IsActive);
        using (var second = AppServices.TryBeginModOperation()) Assert.Null(second);
        if (cancel)
        {
            intent.SetCanceled(TestContext.Current.CancellationToken);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        else
        {
            intent.SetException(new HttpRequestException());
            await Assert.ThrowsAsync<HttpRequestException>(() => pending);
        }
        Assert.False(AppServices.InstanceBusy);
        using var retry = AppServices.TryBeginModOperation();
        Assert.NotNull(retry);
        Assert.True(game.Mods().InstallFromZip(game.MakeZip("Demo", "3.0")).Success);
    }

    [Theory]
    [InlineData("Demo", "3.0")]
    [InlineData("Other", "1.0")]
    [InlineData(null, null)]
    public void ScanRemovesChangedOrDeletedFolderWithoutClearingOtherResults(string? id, string? version)
    {
        using var game = new TestGame();
        var folder = game.AddMod("legacy", "Demo", "1.0");
        game.AddMod("keep", "OtherMod", "2.0");
        var service = game.Mods();
        var original = service.Scan();
        var updates = new UpdateCenter();
        foreach (var mod in original)
            updates.Set(mod.UpdateKey, mod.Id, new() { Success = true, LocalVersion = mod.Version, UpdateAvailable = true });
        var old = original.Single(m => m.Id == "Demo");
        var bound = service.ForUpdate(old, () => updates.Get(old) != null);
        Assert.Null(bound.ValidateUpdate());
        updates.DiscardStaleResults(original);
        Assert.Equal(2, updates.UpdatableCount);
        if (id == null) Directory.Delete(folder, true);
        else game.AddMod("legacy", id, version!);
        Assert.NotNull(bound.ValidateUpdate());
        var current = service.Scan();
        if (id != null) Assert.Null(updates.Get(current.Single(m => m.UpdateKey == "legacy")));
        updates.DiscardStaleResults(current);
        Assert.Null(updates.Get(old));
        Assert.NotNull(updates.Get("keep"));
        Assert.Equal(1, updates.UpdatableCount);
        Assert.False(bound.InstallFromZip(game.MakeZip("Demo", "2.0")).Success);
    }

    [Theory]
    [InlineData("disk")]
    [InlineData("result")]
    [InlineData("duplicate")]
    public async Task UpdateRevalidatesBeforeReplacingFilesAndNeverRetriesAStaleWrite(string change)
    {
        using var game = new TestGame();
        game.AddMod("Demo", "Demo", "1.0", ("preset.txt", "keep"));
        var service = game.Mods();
        var mod = Assert.Single(service.Scan());
        var current = true;
        var update = service.ForUpdate(mod, () => current);
        Assert.Null(update.ValidateUpdate());
        var zip = game.MakeZip("Demo", "2.0");
        using var server = new SlowServer(File.ReadAllBytes(zip));
        var pending = update.InstallFromUrlAsync(server.Url, ct: TestContext.Current.CancellationToken);
        await server.Requested.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        if (change == "disk") game.AddMod("Demo", "Demo", "3.0");
        else if (change == "duplicate") game.AddMod("other", "Demo", "3.0");
        else current = false;
        server.Release();
        var result = await pending;
        Assert.False(result.Success);
        Assert.False(result.CanRetryDownload);
        Assert.Contains("重新检查", result.Message);
        Assert.Equal("keep", game.Read("Demo", "preset.txt"));
        Assert.Empty(game.TempFolders());
        Assert.DoesNotContain(service.Scan(), m => m.Version == "2.0");
        Assert.True(service.InstallFromZip(zip).Success); // 仍允许用户明确手选历史版本。
        Assert.Equal("keep", game.Read("Demo", "preset.txt"));
    }

    [Fact]
    public async Task OnlyExternalChangesInvalidateBatchAndOnlyInstallNotifiesLocalPages()
    {
        var updates = new UpdateCenter();
        var invalidations = 0;
        var installs = 0;
        updates.Invalidated += () => ++invalidations;
        updates.LocalModsChanged += () => ++installs;
        Assert.True(await updates.CheckAllAsync([], ct: TestContext.Current.CancellationToken));
        Assert.Equal(0, invalidations);
        updates.SourcesChanged();
        updates.ClearForMod("unknown");
        Assert.Equal(2, invalidations);
        Assert.Equal(0, installs);
        updates.Set("folder", "Demo", new() { Success = true, UpdateAvailable = true });
        updates.Installed("Demo");
        Assert.Equal(0, updates.UpdatableCount);
        Assert.Equal(4, invalidations);
        Assert.Equal(1, installs);
        updates.Installed("Another");
        Assert.Equal(2, installs);
    }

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
        Assert.False(result.CanRetryDownload);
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
        private readonly TaskCompletionSource _requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Requested => _requested.Task;
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SlowServer(byte[] body, string? mediaType = null, string? attachment = null, bool chunked = false, int status = 200)
        {
            var port = FreePort();
            Url = $"http://127.0.0.1:{port}/mod.zip";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();

            _ = Task.Run(async () =>
            {
                var context = await _listener.GetContextAsync();
                _requested.TrySetResult();
                await _release.Task;
                context.Response.StatusCode = status;
                if (chunked) context.Response.SendChunked = true;
                else context.Response.ContentLength64 = body.Length;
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
    [InlineData(503, null, true)]
    [InlineData(200, "invalid", false)]
    [InlineData(200, null, false)]
    public async Task OnlyTransferFailuresPermitAnotherSource(int status, string? hash, bool retry)
    {
        using var game = new TestGame();
        using var server = new SlowServer(File.ReadAllBytes(game.MakeZip("WrongId", "2.0")), status: status);
        server.Release();
        var result = await game.Mods().InstallFromUrlAsync(server.Url, expectedId: "Demo", expectedSha256: hash,
            ct: TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Equal(retry, result.CanRetryDownload);
        Assert.Empty(game.Mods().Scan());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadProgressUsesActualLengthAndShowsVerificationAndInstall(bool chunked)
    {
        using var game = new TestGame();
        var zip = game.MakeZip("Demo", "2.0");
        using var server = new SlowServer(File.ReadAllBytes(zip), chunked: chunked);
        server.Release();
        var steps = new List<InstallProgress>();
        var result = await game.Mods().InstallFromUrlAsync(server.Url, new InlineProgress<InstallProgress>(steps.Add),
            TestContext.Current.CancellationToken, expectedId: "Demo", expectedSha256: ModService.ComputeSha256(zip));
        Assert.True(result.Success, result.Message);
        Assert.Equal("正在校验文件…", steps[^2].Message);
        Assert.Equal("正在安装…", steps[^1].Message);
        Assert.Null(steps[^1].Percent);
        if (chunked) Assert.All(steps, step => Assert.Null(step.Percent));
        else
        {
            Assert.Equal(0, steps[0].Percent);
            Assert.Equal(100, steps[^3].Percent);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AuroraDownloadReportsBytesAndRejectsConcurrentUpdateBeforeVerification(bool chunked)
    {
        // 只下载本地测试数据；故意不匹配的站点哈希保证不会调用安装器或替换程序。
        using var server = new SlowServer(new byte[524288], chunked: chunked);
        var version = $"test-{Guid.NewGuid():N}";
        var info = new AppUpdateInfo(version, "测试", server.Url, DownloadUrl: server.Url, Sha256: "invalid");
        var steps = new List<InstallProgress>();
        var token = TestContext.Current.CancellationToken;
        var pending = AppSelfUpdater.ApplyAsync(info, AppDistribution.Portable,
            new InlineProgress<InstallProgress>(steps.Add), token);
        var duplicate = await AppSelfUpdater.ApplyAsync(info, AppDistribution.Portable, ct: token);
        server.Release();
        var result = await pending;
        Assert.False(duplicate.Success);
        Assert.Contains("进行中", duplicate.Message);
        Assert.False(result.Success);
        Assert.False(result.ShouldExit);
        Assert.Contains("校验失败", result.Message);
        Assert.Contains("正在校验", steps[^1].Message);
        Assert.Null(steps[^1].Percent);
        Assert.Contains("512 KB", steps[^2].Message);
        if (chunked) Assert.All(steps, step => Assert.Null(step.Percent));
        else
        {
            var values = steps.Where(step => step.Percent.HasValue).Select(step => step.Percent!.Value).ToArray();
            Assert.Equal(0, values[0]);
            Assert.Equal(100, values[^1]);
            Assert.Equal(values.Distinct().Order(), values);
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
        Assert.Equal(mediaType == "text/html", result.CanRetryDownload);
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
        Assert.False(secondUrl.CanRetryDownload);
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
