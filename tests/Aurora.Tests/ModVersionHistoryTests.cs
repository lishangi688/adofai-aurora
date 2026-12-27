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
    public void HistoryConfirmsHotfixWhileAnotherSourceSuppliesTheFile()
    {
        var mod = new InstalledMod { Id = "Demo", Version = "2.1.2" };
        const string version = "2.1.2_hotfix1";
        var site = new UpdateCheckResult
        {
            Success = true, LocalVersion = mod.Version, RemoteVersion = version, SiteSlug = "demo",
            UpdateAvailable = true, HasInstallFile = false, History = [Stamp(version, 25), Stamp(mod.Version, 12)],
        };
        var repository = GitHubUpdateService.ParseRepositoryJson(
            """{"Releases":[{"Id":"Demo","Version":"v2.1.2_hotfix1","DownloadUrl":"https://example.org/hotfix.zip"}]}""",
            mod.Id, mod.Version);
        Assert.True(repository.VersionSchemeMismatch);
        var result = UpdateCenter.Merge(mod, site, [], repository, null);
        Assert.True(result.UpdateAvailable);
        Assert.False(result.VersionSchemeMismatch);
        Assert.Same(site.History, result.History);
        Assert.Equal(repository.DownloadUrl, result.DownloadUrl);
        Assert.False(repository.UpdateAvailable);
        var rollback = Result(mod.Version, version, Stamp(version, 12), Stamp(mod.Version, 25));
        Assert.False(UpdateCenter.Merge(mod, site, [rollback], repository, null).UpdateAvailable);
    }

    [Fact]
    public void SiteMappingBeatsNamesAndAmbiguousMatchesAreSkipped()
    {
        var local = new InstalledMod { Id = "Demo", DisplayName = "Demo Plus" };
        var byId = new SiteModMatch("2.0", "a", "MOD", null, "Demo");
        var byName = new SiteModMatch("3.0", "b", "MOD", null, "Demo Plus");
        var mapped = new SiteModMatch("4.0", "c", "MOD", null, "Renamed", InstalledId: "Demo");
        var map = new Dictionary<string, List<SiteModMatch>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Demo"] = [byId], ["Demo Plus"] = [byName], ["demoplus"] = [byName],
        };
        Assert.Null(UpdateCenter.FindSiteMod(local, map));
        map["Demo"].Add(mapped);
        Assert.Same(mapped, UpdateCenter.FindSiteMod(local, map));
        map["Demo"] = [mapped with { InstalledId = "Unrelated" }];
        Assert.Same(byName, UpdateCenter.FindSiteMod(local, map));
    }

    [Fact]
    public void MatchEachSourceByIdDisplayNameOrMappingAndRejectAmbiguity()
    {
        var local = new InstalledMod { Id = "Demo", DisplayName = "Demo Plus", Version = "1.0" };
        var tuf = new TufSource();
        var modlist = new ModlistSource();
        var a = new RemoteMod("tuf", "a", "a", "Demo", null, null, null, [], "3", null, 0, 0, null, null, ModLoader.Umm);
        var b = a with { SourceId = "modlist", Id = "b", Slug = "b", Name = "Demo Plus" };
        var map = new Dictionary<string, List<(IRemoteSource, RemoteMod)>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Demo"] = [(tuf, a)], ["Demo Plus"] = [(modlist, b)], ["demoplus"] = [(modlist, b)],
        };
        string? owner = null;
        string[] Matches() => UpdateCenter.MatchRemoteMods(local, map, [tuf, modlist], k => k == "modlist:b" ? owner : null)
            .Select(e => e.Mod.Id).ToArray();
        Assert.Equal(["a", "b"], Matches());
        map["Demo Plus"].Add((modlist, b with { Id = "c", Slug = "c" }));
        Assert.Equal(["a"], Matches());
        owner = local.Id;
        Assert.Equal(["a", "b"], Matches());
        owner = "Other";
        Assert.Equal(["a", "c"], Matches());
        map.Remove("Demo Plus");
        map.Remove("demoplus");
        map["Demo"].Add((modlist, b with { Name = "Renamed" }));
        owner = local.Id;
        Assert.Equal(["a", "b"], Matches());
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("json")]
    [InlineData("http")]
    public async Task UnavailableDetailsTryAnotherCopy(string fault)
    {
        var attempts = 0;
        var result = new UpdateCheckResult { Alternatives = [new() { RemoteVersion = "2.0", SourceLabel = "TUF" }] };
        var install = await ModUpdateDownload.RunAsync(result, _ => true, _ =>
        {
            if (++attempts == 2) return Task.FromResult(new InstallResult(true, "完成"));
            throw fault switch
            {
                "timeout" => new TaskCanceledException("timeout", new TimeoutException()),
                "json" => new JsonException(),
                _ => (Exception)new HttpRequestException(),
            };
        }, TestContext.Current.CancellationToken);
        Assert.True(install.Success);
        Assert.Contains("TUF 版本 2.0", install.Message);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public void DownloadPreferenceChoosesOnlyAnAvailableCopyOfTheWinningVersion()
    {
        var mod = new InstalledMod { Id = "Demo", Version = "1.0" };
        var site = Result("1.0", "2.0", Stamp("1.0", 15), Stamp("2.0", 23));
        site.SiteSlug = "demo";
        var remote = Result("1.0", "v2.0");
        remote.RemoteSourceId = "modrift";
        remote.RemoteSlug = "demo-remote";
        var github = Result("1.0", "2.0");
        UpdateCheckResult Pick(string? preference) => UpdateCenter.Merge(mod, site, [remote], github, null, preference);
        Assert.Equal("demo", Pick(null).SiteSlug);
        Assert.Equal("demo", Pick("tuf").SiteSlug);
        Assert.Equal("demo", Pick(RemoteSources.RepositoryId).SiteSlug);
        github.DownloadUrl = "file:///example.zip";
        Assert.Null(Pick(RemoteSources.RepositoryId).DownloadUrl);
        var selected = Pick("modrift");
        Assert.Equal("demo-remote", selected.RemoteSlug);
        Assert.Null(selected.SiteSlug);
        Assert.Equal("v2.0", selected.RemoteVersion);
        github.DownloadUrl = "https://example.org/Demo.zip";
        Assert.Equal(github.DownloadUrl, Pick(RemoteSources.RepositoryId).DownloadUrl);
        Assert.Equal("demo", Pick(RemoteSources.SiteId).SiteSlug);
        github = Result("1.0", "3.0");
        github.DownloadUrl = "https://example.org/New.zip";
        Assert.Equal(github.DownloadUrl, Pick("modrift").DownloadUrl);
        Assert.Equal("3.0", Pick(RemoteSources.SiteId).RemoteVersion);
    }

    [Fact]
    public void MissingPackageKeepsHistoryButCannotWinDownloadOrCauseDowngrade()
    {
        var mod = new InstalledMod { Id = "Demo", Version = "1.0" };
        var site = new UpdateCheckResult
        {
            Success = true, UpdateAvailable = true, HasInstallFile = false, SiteSlug = "demo",
            LocalVersion = "1.0", RemoteVersion = "3.0", History = [Stamp("3.0", 11), Stamp("1.0", 6), Stamp("2.0", 1)],
        };
        var remote = Result("1.0", "v3.0");
        remote.RemoteSourceId = "modrift";
        remote.RemoteSlug = "demo";
        var github = Result("1.0", "2.0");
        github.DownloadUrl = "https://example.invalid/d.zip";
        var result = UpdateCenter.Merge(mod, site, [remote], github, null, "site");
        Assert.True(result.UpdateAvailable);
        Assert.Equal("modrift", result.RemoteSourceId);
        Assert.Empty(result.Alternatives);
        var unavailable = UpdateCenter.Merge(mod, site, [], github, null);
        Assert.False(unavailable.UpdateAvailable);
        Assert.False(unavailable.HasInstallFile);
        Assert.Equal("3.0", unavailable.RemoteVersion);
        Assert.Contains("暂无可用", unavailable.ShortStatus);
        Assert.Empty(unavailable.Alternatives);
        github.DownloadUrl = null;
        Assert.False(UpdateCenter.Merge(mod, null, [], github, null).HasInstallFile);
    }

    [Fact]
    public async Task TransferFailureTriesSameVersionBeforeAnOlderSiteUpgrade()
    {
        var mod = new InstalledMod { Id = "Demo", Version = "1.0" };
        var site = Result("1.0", "2.0");
        site.SiteSlug = "demo";
        site.SourceLabel = "ATL";
        var remote = Result("1.0", "v3.0");
        remote.RemoteSourceId = "modrift";
        remote.RemoteSlug = "demo";
        remote.SourceLabel = "modrift";
        var github = Result("1.0", "3.0");
        github.DownloadUrl = "https://example.invalid/d.zip";
        github.SourceLabel = "GitHub";
        var result = UpdateCenter.Merge(mod, site, [remote], github, null, RemoteSources.RepositoryId);
        var attempts = new List<string?>();
        var install = await ModUpdateDownload.RunAsync(result, _ => true, candidate =>
        {
            attempts.Add(candidate.SourceLabel);
            if (candidate.DownloadUrl != null) throw new HttpRequestException();
            return Task.FromResult(candidate == site ? new InstallResult(true, "完成", "Demo") : InstallResult.DownloadFailed("未提供链接"));
        }, TestContext.Current.CancellationToken);
        Assert.Equal(["GitHub", "modrift", "ATL"], attempts);
        Assert.True(install.Success);
        Assert.Contains("ATL 版本 2.0", install.Message);
        Assert.Equal("Demo", install.ModId);
    }

    [Fact]
    public async Task ChangingSourceOrCancellingStopsFallback()
    {
        var settings = new AppSettings { CustomSiteUrl = "https://one.example", CheckGitHubUpdates = true };
        var fallback = new UpdateCheckResult { RemoteSourceId = "custom", SiteIdentity = new AdofaiToolsClient(settings.CustomSiteUrl, null).SiteIdentity };
        var result = new UpdateCheckResult { DownloadUrl = "https://example.invalid/a.zip", Alternatives = [fallback] };
        Assert.True(ModUpdateDownload.Matches(fallback, settings));
        settings.DisabledSources.Add("custom");
        Assert.False(ModUpdateDownload.Matches(fallback, settings));
        settings.DisabledSources.Clear();
        var attempts = 0;
        var changed = await ModUpdateDownload.RunAsync(result, c => ModUpdateDownload.Matches(c, settings), _ =>
        {
            ++attempts;
            settings.CustomSiteUrl = "https://two.example";
            return Task.FromResult(InstallResult.DownloadFailed("不可用"));
        }, TestContext.Current.CancellationToken);
        Assert.False(changed.Success);
        Assert.Contains("重新检查", changed.Message);
        Assert.Equal(1, attempts);
        await Assert.ThrowsAsync<OperationCanceledException>(() => ModUpdateDownload.RunAsync(result, _ => true,
            _ => { ++attempts; throw new OperationCanceledException(); }, TestContext.Current.CancellationToken));
        Assert.Equal(2, attempts);
        await ModUpdateDownload.RunAsync(result, _ => true, _ => { ++attempts; return Task.FromResult(new InstallResult(false, "拒绝写入")); },
            TestContext.Current.CancellationToken);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task BrowsingSameSlugResourcePackCannotChangeModDownload()
    {
        var slug = Guid.NewGuid().ToString("N");
        using var http = new HttpClient(new Reply(uri =>
        {
            var kind = uri.Query == "?type=resourcepack" ? "resourcepack" : "mod";
            return uri.AbsolutePath.EndsWith("/versions", StringComparison.Ordinal)
                ? $$"""[{"version":"1","files":[{"downloadUrls":[{"loader":"UMM","url":"/{{kind}}.zip"}]}]}]"""
                : $$"""{"_id":"{{kind}}","slug":"{{slug}}","title":"Demo","resourceType":"{{kind}}"}""";
        }));
        var source = new ModriftSource(http);
        var ct = TestContext.Current.CancellationToken;
        var mod = await source.GetResourceAsync(slug, "MOD", ct);
        var pack = await source.GetResourceAsync(slug, "resourcepack", ct);
        Assert.NotNull(mod);
        Assert.NotNull(pack);
        Assert.Equal("resourcepack", RemoteCatalog.ToListItem(pack.Mod).ResourceType);
        Assert.Equal("resourcepack", RemoteCatalog.ToDetail(pack).ResourceType);
        Assert.NotEqual(RemoteSources.FavoriteKey(source, slug, pack.Mod.ResourceType), RemoteSources.InstallKey(source, slug));
        Assert.Equal(RemoteSources.InstallKey(source, slug), RemoteSources.FavoriteKey(source, slug, "MOD"));
        Assert.Equal("https://modrift.org/mod.zip", (await source.ResolveDownloadAsync(slug, mod.FindVersion()!, "windows", ct))?.Url);
    }

    [Fact]
    public async Task ModriftRetainsEmptyAndIncompatibleRecommendationsAsHistoryOnly()
    {
        var slug = Guid.NewGuid().ToString("N");
        var handler = new Reply(uri => uri.AbsolutePath.EndsWith("/versions", StringComparison.Ordinal) ? """
            [{"version":"4","isLatest":true,"files":[]},
             {"version":"3","files":[{"downloadUrls":[{"loader":"melonloader","url":"/ml"}]}]},
             {"version":"2","files":[{"originalName":"demo_ML.zip","downloadUrls":[{"url":"/other"}]}]},
             {"version":"1","files":[{"loaders":["UMM"],"downloadUrls":[{"url":"/umm"}]}]}]
            """ : $$"""{"_id":"x","slug":"{{slug}}","title":"Demo"}""");
        using var http = new HttpClient(handler);
        var source = new ModriftSource(http);
        var detail = await source.GetModDetailAsync(slug, TestContext.Current.CancellationToken);
        Assert.NotNull(detail);
        Assert.Equal("4", detail.Mod.LatestVersion);
        Assert.False(detail.Mod.HasInstallFile);
        Assert.Equal(4, detail.Mod.History!.Count);
        Assert.Equal([false, false, false, true], detail.Versions.Select(v => v.HasInstallFile));
        Assert.Equal("暂无安装包", RemoteCatalog.LocalStateOf(detail.Mod, new Dictionary<string, string> { [detail.Mod.Name] = "1" }));
        Assert.False(RemoteCatalog.ToListItem(detail.Mod).HasInstallFile);
        var displayed = RemoteCatalog.ToDetail(detail);
        Assert.False(displayed.FindVersion()!.HasInstallFile);
        Assert.True(displayed.FindVersion("1")!.HasInstallFile);
        Assert.Null(await source.ResolveDownloadAsync(slug, detail.FindVersion()!, "windows", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ModriftLoaderChangeDoesNotHideOlderUmmPackageOrRecommendMl()
    {
        var slug = Guid.NewGuid().ToString("N");
        var handler = new Reply(uri => uri.AbsolutePath.EndsWith("/versions", StringComparison.Ordinal) ? """
            [{"version":"3","isLatest":true,"files":[{"loaders":["MelonLoader"],"downloadUrls":[{"url":"/ml"}]}]},
             {"version":"2","files":[{"downloadUrls":[{"loader":"BepInEx","url":"/other"}]}]},
             {"version":"1","files":[{"loaders":["UMM"],"downloadUrls":[{"url":"/fallback"},{"loader":"UMM","url":"/umm"}]}]}]
            """ : $$"""{"_id":"x","slug":"{{slug}}","title":"Demo"}""");
        using var http = new HttpClient(handler);
        var source = new ModriftSource(http);
        var ct = TestContext.Current.CancellationToken;
        var detail = await source.GetModDetailAsync(slug, ct);
        Assert.NotNull(detail);
        Assert.Equal(ModLoader.Umm, detail.Mod.Loader);
        Assert.Equal("3", detail.Mod.LatestVersion);
        Assert.False(detail.Mod.HasInstallFile);
        Assert.Equal([false, false, true], detail.Versions.Select(v => v.HasInstallFile));
        Assert.Null(await source.ResolveDownloadAsync(slug, detail.FindVersion()!, "windows", ct));
        Assert.Equal("https://modrift.org/umm", (await source.ResolveDownloadAsync(slug, detail.FindVersion("1")!, "windows", ct))?.Url);
    }

    [Fact]
    public void PreferredSourceCannotOverrideRollbackOrUncertainVersions()
    {
        var mod = new InstalledMod { Id = "Demo", Version = "1.0" };
        var older = Result("1.0", "2.0", Stamp("1.0", 25), Stamp("2.0", 20));
        var github = Result("1.0", "2.0");
        github.DownloadUrl = "https://example.org/old.zip";
        var merged = UpdateCenter.Merge(mod, older, [], github, null, RemoteSources.RepositoryId);
        Assert.False(merged.UpdateAvailable);
        Assert.Null(merged.DownloadUrl);
        var test = Result("1.0", "1.0_dev");
        test.RemoteSourceId = "tuf";
        Assert.False(UpdateCenter.Merge(mod, null, [test], null, null, "tuf").UpdateAvailable);
    }

    [Fact]
    public void PreferredCatalogRespectsEnabledSourcesAndDoesNotReorderThem()
    {
        SourceChoice[] choices = [new("ATL", null), new("modrift", new ModriftSource())];
        Assert.Equal(0, RemoteSources.PreferredIndex(choices, null));
        Assert.Equal(1, RemoteSources.PreferredIndex(choices, "modrift"));
        Assert.Equal(0, RemoteSources.PreferredIndex(choices, "tuf"));
        Assert.Equal(0, RemoteSources.PreferredIndex(choices, RemoteSources.RepositoryId));
        Assert.Equal(-1, RemoteSources.PreferredIndex([], "site"));
        Assert.Equal(RemoteSources.SiteId, choices[0].Id);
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
        remote.RemoteSlug = "demo";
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
    public void AmbiguousReleaseKeepsNewVersionAndDoesNotSubstituteAnOlderDownload()
    {
        using var doc = JsonDocument.Parse("""
            {"assets":[{"name":"Demo-full.zip","browser_download_url":"https://example.org/full.zip"},
                       {"name":"Demo-lite.zip","browser_download_url":"https://example.org/lite.zip"}]}
            """);
        var gitHub = GitHubUpdateService.SelectReleaseDownload(doc.RootElement, "Demo", "windows", "1.0", "v3.0");
        Assert.True(gitHub.Success);
        Assert.False(gitHub.HasInstallFile);
        var site = Result("1.0", "2.0");
        site.SiteSlug = "demo";
        var result = UpdateCenter.Merge(new InstalledMod { Id = "Demo", Version = "1.0" }, site, [], gitHub, null);
        Assert.Equal("v3.0", result.RemoteVersion);
        Assert.False(result.UpdateAvailable);
        Assert.False(result.HasSiteFallback);
        Assert.Contains("暂无可用", result.ShortStatus);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("file:///C:/Demo.zip")]
    [InlineData("relative/path.zip")]
    public void MissingRepositoryLinkCanUseOnlyAMatchingSiteCopy(string? url)
    {
        var mod = new InstalledMod { Id = "Demo", Version = "1.0" };
        var json = JsonSerializer.Serialize(new { Releases = new[] { new { mod.Id, Version = "v3.0", DownloadUrl = url } } });
        var repository = GitHubUpdateService.ParseRepositoryJson(json, mod.Id, mod.Version);
        Assert.True(repository.Success);
        Assert.False(repository.HasInstallFile);
        Assert.Null(repository.DownloadUrl);
        var missing = UpdateCenter.Merge(mod, null, [], repository, null);
        Assert.Equal("v3.0", missing.RemoteVersion);
        Assert.False(missing.UpdateAvailable);
        var site = Result("1.0", "3.0");
        site.SiteSlug = "demo";
        var match = UpdateCenter.Merge(mod, site, [], repository, null, RemoteSources.RepositoryId);
        Assert.True(match.UpdateAvailable);
        Assert.Equal("demo", match.SiteSlug);
        Assert.Empty(match.Alternatives);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://example.org/Other.zip")]
    public void UnrelatedRepositoryEntryCannotHideSiteUpdate(string? url)
    {
        var mod = new InstalledMod { Id = "Demo", Version = "1.0" };
        var json = JsonSerializer.Serialize(new { Releases = new[] { new { Id = "Other", Version = "3.0", DownloadUrl = url } } });
        var repository = GitHubUpdateService.ParseRepositoryJson(json, mod.Id, mod.Version);
        var site = Result("1.0", "2.0");
        site.SiteSlug = "demo";
        var result = UpdateCenter.Merge(mod, site, [], repository, null, RemoteSources.RepositoryId);
        Assert.Equal("2.0", result.RemoteVersion);
        Assert.True(result.UpdateAvailable);
        Assert.Equal("demo", result.SiteSlug);
        Assert.False(repository.Success);
        Assert.Null(repository.DownloadUrl);
    }

    [Theory]
    [InlineData("""[{"Version":"2.0"}]""", true)]
    [InlineData("""[{"Id":"  ","Version":"2.0"}]""", true)]
    [InlineData("""[{"Id":"dEMo","Version":"2.0"}]""", true)]
    [InlineData("""[{"Id":"Other","Version":"3.0"},{"Version":"2.0"}]""", false)]
    [InlineData("""[{"Id":"Other","Version":"3.0"},{"Id":"Demo","Version":"2.0"}]""", true)]
    public void OnlySingleReleaseCanOmitModId(string releases, bool accepted)
    {
        var result = GitHubUpdateService.ParseRepositoryJson($$"""{"Releases":{{releases}} }""", "Demo", "1.0");
        Assert.Equal(accepted, result.Success);
        Assert.Equal(accepted ? "2.0" : null, result.RemoteVersion);
    }

    [Fact]
    public void RepositoryNeedsAVersionEvenWhenTheDownloadLinkIsValid()
    {
        const string json = """{"Releases":[{"Id":"Demo","DownloadUrl":"https://example.org/Demo.zip"}]}""";
        var result = GitHubUpdateService.ParseRepositoryJson(json, "Demo", "1.0");
        Assert.False(result.Success);
        Assert.False(result.UpdateAvailable);
        Assert.Null(result.DownloadUrl);
    }

    [Theory]
    [InlineData("3.0", true)]
    [InlineData("2.0", false)]
    public void ReleaseCanSupplyMissingRepositoryPackageOnlyForItsOwnVersion(string version, bool same)
    {
        using var release = JsonDocument.Parse("""
            {"assets":[{"name":"Demo.zip","browser_download_url":"https://example.org/Demo.zip"}]}
            """);
        var repository = GitHubUpdateService.ParseRepositoryJson(
            $$"""{"Releases":[{"Id":"Demo","Version":"{{version}}"}]}""", "Demo", "1.0");
        var result = GitHubUpdateService.SelectReleaseDownload(release.RootElement, "Demo", "windows", "1.0", "v3.0", repository);
        Assert.Equal(same, result.HasInstallFile);
        Assert.Equal(same ? "https://example.org/Demo.zip" : null, result.DownloadUrl);
        Assert.Equal(same ? "v3.0" : version, result.RemoteVersion);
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
