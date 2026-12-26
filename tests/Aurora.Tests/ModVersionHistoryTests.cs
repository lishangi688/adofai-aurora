using System.Net;
using System.Net.Http;
using System.Text.Json;
using AdofaiModManager.Models;
using AdofaiModManager.Services;
using AdofaiModManager.Services.Sources;
using Xunit;

namespace AdofaiModManager.Tests;

public sealed class ModVersionHistoryTests
{
    private static VersionStamp Stamp(string name, int day) => new(name, new DateTime(2026, 12, day));

    [Theory]
    [InlineData("2.1.2_prerelease1", "2.1.2_hotfix1")]
    [InlineData("2.1.2", "2.1.2_hotfix1")]
    [InlineData("2.0.0_nightly3", "2.0.0_beta1")]
    [InlineData("26w45b", "26.5.2")]
    [InlineData("3.4.2-171", "3.4.2-172")]
    [InlineData("2.1.0_beta3", "2.1.0_beta2")]
    [InlineData("5.2.0.1314.0063", "3.4-170")]
    public void DatesTakePrecedenceOverNumbersAndDisplayOrder(string local, string recommended)
    {
        VersionStamp[] history = [Stamp(local, 6), Stamp(recommended, 25)];
        Assert.Equal(VersionRelation.RemoteNewer, VersionScheme.Evaluate(local, recommended, history));
        Assert.Equal(VersionRelation.RemoteOlder, VersionScheme.Evaluate(recommended, local, history));
        Assert.Equal("可更新", VersionScheme.Badge(local, recommended, history));
        Assert.Equal("已安装", VersionScheme.Badge(recommended, local, history));
        var detail = new ModDetail
        {
            LatestVersion = new() { VersionId = recommended },
            Versions = history.Select(v => new ModVersion { VersionId = v.Version, PublishedAt = v.Date }).ToList(),
        };
        Assert.True(SiteVersionPolicy.IsRemoteNewer(local, recommended, detail));
        Assert.False(SiteVersionPolicy.IsRemoteNewer(recommended, local, detail));
    }

    [Theory]
    [InlineData(" v2.0.0_BETA1 ", "2.0.0_beta1", true)]
    [InlineData("1.10", "11.0", false)]
    [InlineData("v1.0 (dev)", "1.0", false)]
    [InlineData("1.0-beta1", "1.0_beta1", false)]
    [InlineData("dev", "vdev", false)]
    public void IdentityKeepsSeparatorsAndLabels(string a, string b, bool equal)
    {
        Assert.Equal(equal, VersionScheme.Identical(a, b));
        Assert.Equal(!equal, VersionScheme.NeedsHistory(a, b));
    }

    [Theory]
    [InlineData("1.9.0", "1.10.0")]
    [InlineData("1.0", "1.0.1")]
    [InlineData("2.1.1", "2.1.2_hotfix1")]
    [InlineData("26w40c", "26w42a")]
    [InlineData("26w40b", "26w40c")]
    [InlineData("3.4-9", "3.4-10")]
    [InlineData("2.1.0-beta2", "2.1.0-beta3")]
    public void ComparableLabelsStillWorkWhenHistoryIsOffline(string a, string b)
    {
        Assert.True(VersionScheme.IsRemoteNewer(a, b));
        Assert.False(VersionScheme.IsRemoteNewer(b, a));
        Assert.False(VersionScheme.IsRemoteNewer(a, a));
    }

    [Theory]
    [InlineData("26w45b", "26.5.2")]
    [InlineData("dev-20261226", "3.0.0")]
    [InlineData("1.0.0+local.27", "2.0.0")]
    [InlineData("2.1.2_hotfix1", "2.1.2")]
    [InlineData("2.1.2_beta1", "2.1.2_hotfix1")]
    [InlineData("2.1.2 (test)", "2.1.2")]
    public void UnlistedBuildIsNotAssumedOlder(string local, string target)
    {
        VersionStamp[] history = [Stamp(target, 25), Stamp("0.1", 1)];
        Assert.Equal(VersionRelation.Unknown, VersionScheme.Evaluate(local, target, history));
        Assert.Equal("版本不同", VersionScheme.Badge(local, target, history));
        Assert.False(VersionScheme.IsRemoteNewer(null, target));
    }

    [Fact]
    public void ConflictingIdentityOrTiedDatesDoNotTriggerAnUpdate()
    {
        Assert.Equal(VersionRelation.Unknown, VersionScheme.Evaluate("1", "2", [Stamp("2", 4), Stamp("1", 4)]));
        Assert.Equal(VersionRelation.Unknown, VersionScheme.Evaluate("1", "2", [Stamp("2", 4), Stamp("1", 3), Stamp("v1", 2)]));
        Assert.Equal(VersionRelation.RemoteOlder, VersionScheme.Evaluate("dev", "stable", [new("dev", null), new("stable", null)]));
    }

    private static UpdateCheckResult Result(string local, string target, params VersionStamp[] history) => new()
    {
        Success = true, LocalVersion = local, RemoteVersion = target, History = history,
        UpdateAvailable = VersionScheme.Evaluate(local, target, history) == VersionRelation.RemoteNewer,
        VersionSchemeMismatch = VersionScheme.Evaluate(local, target, history) == VersionRelation.Unknown,
    };

    [Fact]
    public void LaggingSiteAndInconclusiveGitHubCannotHideHotfixOrChangeDownloadSource()
    {
        const string local = "2.1.2", target = "2.1.2_hotfix1";
        var site = Result(local, "2.0.0_beta1");
        var remote = Result(local, target, Stamp(target, 25), Stamp(local, 24));
        remote.RemoteSourceId = "modrift";
        remote.RemoteSlug = "iridium";
        var github = Result(local, target);
        Assert.Same(remote, UpdateCenter.Best(site, remote));
        Assert.Same(remote, UpdateCenter.Best(remote, github));
        Assert.Same(remote, UpdateCenter.Best(remote, Result(local, target, Stamp(target, 25), Stamp(local, 24))));
        var merged = UpdateCenter.Combine(remote, github, null);
        Assert.True(merged.UpdateAvailable);
        Assert.Equal("modrift", merged.RemoteSourceId);
        Assert.Equal("iridium", merged.RemoteSlug);
        Assert.Equal(target, merged.RemoteVersion);
        Assert.False(merged.HasSiteFallback);
    }

    [Fact]
    public void SameTargetPrefersVerifiedHistoryOverNumericFallback()
    {
        var guessed = Result("1.0", "1.1");
        var verified = Result("1.0", "1.1", Stamp("1.1", 25), Stamp("1.0", 12));
        Assert.Same(verified, UpdateCenter.Best(guessed, verified));
        Assert.Same(verified, UpdateCenter.Best(verified, guessed));
    }

    [Fact]
    public void RecommendationRolledBackToAnOlderUploadBeatsNumericGuess()
    {
        var history = Result("1.0", "2.0", Stamp("1.0", 25), Stamp("2.0", 20));
        var guess = Result("1.0", "2.0");
        Assert.False(UpdateCenter.Best(history, guess).UpdateAvailable);
        Assert.False(UpdateCenter.Best(guess, history).UpdateAvailable);
    }

    [Fact]
    public void HistoryOrdersTwoDifferentTargetsWithoutComparingUploadTimesAcrossSites()
    {
        var a = Result("2.1.1", "2.1.2", Stamp("2.1.2", 26), Stamp("2.1.1", 23));
        var b = Result("2.1.1", "2.1.2_hotfix1", Stamp("2.1.2_hotfix1", 25), Stamp("2.1.2", 24), Stamp("2.1.1", 22));
        Assert.Same(b, UpdateCenter.Best(a, b));
        Assert.Same(b, UpdateCenter.Best(b, a));
    }

    [Fact]
    public void MergeRejectsLaggingTargetsEvenIfAnIntermediateSourceWins()
    {
        var mod = new InstalledMod { Id = "Demo", Version = "1.0" };
        var site = Result("1.0", "2.0");
        site.SiteSlug = "demo";
        var remote = Result("1.0", "1.1", Stamp("1.1", 25), Stamp("1.0", 20), Stamp("2.0", 10));
        remote.RemoteSourceId = "modrift";
        var github = Result("1.0", "2.0");
        var result = UpdateCenter.Merge(mod, site, [remote], github, null);
        Assert.Equal("1.1", result.RemoteVersion);
        Assert.Equal("modrift", result.RemoteSourceId);
        Assert.True(result.UpdateAvailable);
        Assert.False(result.HasSiteFallback);
        var newerGitHub = UpdateCenter.Merge(mod, site, [remote], Result("1.0", "3.0"), null);
        Assert.Equal("3.0", newerGitHub.RemoteVersion);
        Assert.False(newerGitHub.HasSiteFallback);
    }

    [Fact]
    public void KnownNewerLocalWinsOverAnInconclusiveSource()
    {
        var older = Result("2.0", "1.9", Stamp("2.0", 20), Stamp("1.9", 19));
        var unknown = Result("2.0", "1.10-dev");
        Assert.Same(older, UpdateCenter.Best(older, unknown));
        Assert.Same(older, UpdateCenter.Best(unknown, older));
        var known = Result("dev", "stable", Stamp("dev", 20), Stamp("stable", 19));
        Assert.Same(known, UpdateCenter.Best(known, Result("dev", "stable")));
    }

    [Fact]
    public void ChangingSourcesClearsOldBadgesAndManualRefreshExpiresCachedHistory()
    {
        var center = new UpdateCenter();
        center.Set("test", new UpdateCheckResult { Success = true, UpdateAvailable = true });
        center.SourcesChanged();
        Assert.Empty(center.Results);
        Assert.Equal(0, center.UpdatableCount);
        var generation = ApiCache.Generation;
        SourceCache.Set("test", "old", SourceHttp.DetailTtl);
        center.RefreshCatalog();
        Assert.NotEqual(generation, ApiCache.Generation);
        Assert.False(SourceCache.TryGet("test", SourceHttp.DetailTtl, out _));
    }

    [Fact]
    public void OlderDetailCannotReplaceListRecommendationOrPickAnUnrelatedFile()
    {
        var item = new ModListItem { LatestVersion = new() { VersionId = "2.0" } };
        var detail = new ModDetail { LatestVersion = new() { VersionId = "3.0" }, Versions = [new() { VersionId = "3.0" }] };
        SiteVersionPolicy.UseListRecommendation(item, detail);
        Assert.Null(detail.FindVersion());
        detail.Versions.Add(new() { VersionId = "2.0" });
        Assert.Equal("2.0", detail.FindVersion()?.VersionId);
    }

    [Fact]
    public void RepositoryUsesTheSameConservativeFallback()
    {
        const string json = """{"Releases":[{"Id":"Demo","Version":"2.1.2_hotfix1","DownloadUrl":"https://example.invalid/file"}]}""";
        var unknown = GitHubUpdateService.ParseRepositoryJson(json, "Demo", "2.1.2_dev");
        Assert.False(unknown.UpdateAvailable);
        Assert.True(unknown.VersionSchemeMismatch);
        Assert.Contains("无法判断", unknown.ShortStatus);
        Assert.True(GitHubUpdateService.ParseRepositoryJson(json, "Demo", "2.1.1").UpdateAvailable);
    }

    private sealed class Reply(Func<Uri, string> respond) : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(respond(request.RequestUri!)) });
        }
    }

    [Fact]
    public async Task ModriftKeepsRecommendationAndDatesWithoutExtraRequests()
    {
        var slug = Guid.NewGuid().ToString("N");
        var handler = new Reply(uri => uri.AbsolutePath.EndsWith("/versions", StringComparison.Ordinal) ? """
            [{"version":"2.1.0_beta2","createdAt":"2026-12-12","files":[{"downloadUrls":[{"url":"https://example.invalid/a"}]}]},
             {"version":"2.1.0_beta3","isLatest":true,"createdAt":"2026-12-11","files":[{"downloadUrls":[{"url":"https://example.invalid/b"}]}]}]
            """ : $$"""{"total":1,"mods":[{"_id":"x","slug":"{{slug}}","title":"Iridium"}]}""");
        using var http = new HttpClient(handler);
        var source = new ModriftSource(http);
        var query = new RemoteModQuery(Search: slug);
        var page = await source.GetModsAsync(query, TestContext.Current.CancellationToken);
        var mod = Assert.Single(page.Items);
        Assert.Equal("2.1.0_beta3", mod.LatestVersion);
        Assert.Equal("已安装", RemoteCatalog.LocalStateOf(mod, new Dictionary<string, string> { [mod.Name] = "2.1.0_beta2" }));
        Assert.Equal(2, RemoteCatalog.ToListItem(mod).History!.Count);
        await source.GetModsAsync(query, TestContext.Current.CancellationToken);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task ModlistKeepsListRecommendationEvenWhenDetailOmitsIt()
    {
        var slug = Guid.NewGuid().ToString("N");
        var handler = new Reply(_ => """
            {"mods":[{"name":"Iridium","slug":"iridium","latestVersion":{"version":"2.1.2_hotfix1"},
             "versions":[{"version":"2.1.2","createdAt":"2026-12-24"},{"version":"2.1.2_hotfix1","createdAt":"2026-12-25"}]}]}
            """);
        using var http = new HttpClient(handler);
        var source = new ModlistSource(http);
        var page = await source.GetModsAsync(new(Search: slug), TestContext.Current.CancellationToken);
        var mod = Assert.Single(JsonSerializer.Deserialize<RemoteModPage>(JsonSerializer.Serialize(page))!.Items);
        Assert.Equal("可更新", RemoteCatalog.LocalStateOf(mod, new Dictionary<string, string> { [mod.Name] = "2.1.2" }));
        var detail = new RemoteModDetail(mod with { LatestVersion = "" }, null,
            [new("2.1.2", null, null, false, [], null), new("2.1.2_hotfix1", null, null, false, [], null)]);
        var selected = RemoteCatalog.ToDetail(detail, mod.LatestVersion).FindVersion();
        Assert.Equal(mod.LatestVersion, selected?.VersionId);
        Assert.Null(RemoteCatalog.ToDetail(detail, "deleted").FindVersion());
        var download = await source.ResolveDownloadAsync(mod.Slug, detail.FindVersion(selected!.VersionId)!, "windows", TestContext.Current.CancellationToken);
        Assert.Contains("/download?platform=windows&version=2.1.2_hotfix1", download!.Url);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task RefreshRejectsLateCacheWritesAndCancellationPropagates()
    {
        var old = SourceCache.Generation;
        SourceCache.Clear();
        SourceCache.Set("late", "current", SourceHttp.ListTtl);
        SourceCache.Set("late", "obsolete", SourceHttp.ListTtl, old);
        Assert.True(SourceCache.TryGet("late", SourceHttp.ListTtl, out var body));
        Assert.Equal("current", body);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UpdateCenter.LoadHistoryAsync(_ =>
        {
            cancel.Cancel();
            return Task.FromResult(new ModDetail());
        }, cancel.Token));
        Assert.Null(await UpdateCenter.LoadHistoryAsync(_ => Task.FromException<ModDetail>(new HttpRequestException()), TestContext.Current.CancellationToken));
    }
}
