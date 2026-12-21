using AdofaiModManager.Models;
using AdofaiModManager.Services;
using AdofaiModManager.Services.Sources;
using Xunit;

namespace AdofaiModManager.Tests;

public class SourceDownloadTests
{
    private static RemoteMod Item(string id) =>
        new("test", id, id, id, null, null, null, [], "1.0", null, 0, 0, null, null, ModLoader.Umm);

    [Fact]
    public async Task Catalog_UsesActualPageSizeAndIncludesLaterPagesOnce()
    {
        var calls = new List<int>();
        var items = await UpdateCenter.ReadCatalogAsync((query, _) =>
        {
            calls.Add(query.Page);
            RemoteMod[] entries = query.Page switch
            {
                1 => [Item("A"), Item("B")],
                2 => [Item("B"), Item("C")],
                3 => [Item("D")],
                _ => throw new InvalidOperationException("请求超出末页")
            };
            return Task.FromResult(new RemoteModPage(entries, 5, query.Page, 2));
        }, TestContext.Current.CancellationToken);

        Assert.Equal([1, 2, 3], calls);
        Assert.Equal(["A", "B", "C", "D"], items.Select(m => m.Id));
    }

    [Fact]
    public async Task Catalog_StopsOnRepeatedPageEvenWithIncorrectTotal()
    {
        var calls = 0;
        var items = await UpdateCenter.ReadCatalogAsync((_, _) =>
        {
            calls++;
            return Task.FromResult(new RemoteModPage([Item("A")], int.MaxValue, 1, 1));
        }, TestContext.Current.CancellationToken);

        Assert.Equal(2, calls);
        Assert.Single(items);
    }

    [Fact]
    public async Task Catalog_CancellationDoesNotReturnAPartialList()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UpdateCenter.ReadCatalogAsync((query, _) =>
        {
            cancel.Cancel();
            return Task.FromResult(new RemoteModPage([Item("A")], 1, query.Page, 1));
        }, cancel.Token));
    }

    [Fact]
    public async Task UpdateResults_EmptyScanDropsOldBadgesAndClearResetsCheckState()
    {
        var center = new UpdateCenter();
        center.Set("removed", new UpdateCheckResult { Success = true, UpdateAvailable = true });
        Assert.Equal(1, center.UpdatableCount);
        await center.CheckAllAsync([], ct: TestContext.Current.CancellationToken);
        Assert.True(center.HasChecked);
        Assert.Empty(center.Results);
        Assert.Equal(0, center.UpdatableCount);
        center.ClearAll();
        Assert.False(center.HasChecked);
    }

    [Fact]
    public async Task UpdateResults_CanceledScanDoesNotChangePreviousResults()
    {
        var center = new UpdateCenter();
        center.Set("current", new UpdateCheckResult { Success = true, UpdateAvailable = true });
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => center.CheckAllAsync([], ct: cancel.Token));
        Assert.Single(center.Results);
        Assert.Equal(1, center.UpdatableCount);
    }

    [Fact]
    public void ReplacingDuplicateInstallsClearsOnlyTheirUpdateBadges()
    {
        var center = new UpdateCenter();
        var first = new InstalledMod { Id = "Foo", FolderName = "out", Version = "1" };
        var copy = new InstalledMod { Id = "Foo", FolderName = "Foo", Version = "2" };
        var other = new InstalledMod { Id = "Bar", FolderName = "Bar", Version = "1" };
        var available = new UpdateCheckResult { Success = true, UpdateAvailable = true, RemoteVersion = "3" };
        foreach (var mod in new[] { first, copy, other }) center.Set(mod, available);
        Assert.Equal(3, center.UpdatableCount);

        center.ClearMod("foo");
        Assert.Null(center.Get(first));
        Assert.Null(center.Get(copy));
        Assert.Same(available, center.Get(other));
        Assert.Equal(1, center.UpdatableCount);
        Assert.Single(center.Results);
    }

    [Fact]
    public void RefreshKeepsToggleResultsButRemovesReplacedUpdatedAndMissingMods()
    {
        var center = new UpdateCenter();
        var pending = new UpdateCheckResult { Success = true, UpdateAvailable = true };
        foreach (var name in new[] { "Same", "Replaced", "Updated", "Deleted" })
            center.Set(new InstalledMod { Id = name, FolderName = name, Version = "1", IsEnabled = true }, pending);

        var toggled = new InstalledMod { Id = "Same", FolderName = "Same", Version = "1", IsEnabled = false };
        var replacement = new InstalledMod { Id = "Other", FolderName = "Replaced", Version = "1" };
        var updated = new InstalledMod { Id = "Updated", FolderName = "Updated", Version = "2" };
        Assert.Null(center.Get(replacement));
        Assert.Null(center.Get(updated));
        center.ReconcileInstalled([toggled, replacement, updated]);
        Assert.Same(pending, center.Get(toggled));
        Assert.Single(center.Results);
        Assert.Equal(1, center.UpdatableCount);
        center.ReconcileInstalled([]);
        Assert.Empty(center.Results);
        Assert.Equal(0, center.UpdatableCount);
    }

    [Fact]
    public void LateSingleCheckCannotRepublishAResultAfterReplacement()
    {
        var center = new UpdateCenter();
        var mod = new InstalledMod { Id = "Foo", FolderName = "out", Version = "1" };
        center.ClearMod(mod.Id);
        center.Set(mod, new UpdateCheckResult { Success = true, UpdateAvailable = true }, revision: 0);
        Assert.Empty(center.Results);
        Assert.Equal(0, center.UpdatableCount);
    }

    [Theory]
    [InlineData("text/html", "v3.2.0", false)]
    [InlineData("TEXT/HTML", "mod.zip", false)]
    [InlineData("application/xhtml+xml", "mod.zip", false)]
    [InlineData("application/zip", "download", true)]
    [InlineData("application/octet-stream", "download", true)]
    [InlineData(null, "mod.ZIP", true)]
    [InlineData(null, "download", false)]
    public void DownloadChecksFinalResponse(string? mediaType, string name, bool expected) =>
        Assert.Equal(expected, SourceHttp.LooksLikeArchive(mediaType, name));
}
