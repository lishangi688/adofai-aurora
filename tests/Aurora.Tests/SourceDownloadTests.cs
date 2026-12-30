using AdofaiModManager.Models;
using AdofaiModManager.Services;
using AdofaiModManager.Services.Sources;
using Xunit;

namespace AdofaiModManager.Tests;

public class SourceDownloadTests
{
    [Fact]
    public void DropOnlyAcceptsOneLocalZipPath()
    {
        Assert.True(MainWindow.IsZipDrop([@"D:\我的下载\Demo.ZIP"]));
        Assert.False(MainWindow.IsZipDrop([]));
        Assert.False(MainWindow.IsZipDrop(null));
        Assert.True(MainWindow.IsZipDrop([@"D:\A.zip", @"D:\B.zip"]));
        Assert.False(MainWindow.IsZipDrop([@"D:\A.zip", @"D:\B.7z"]));
        Assert.False(MainWindow.IsZipDrop([@"D:\Demo.zip.exe"]));
        Assert.False(MainWindow.IsZipDrop([@"D:\Demo.7z"]));
        Assert.False(MainWindow.IsZipDrop([@"\\server\share\Demo.zip"]));
        Assert.False(MainWindow.IsZipDrop(["https://example.org/Demo.zip"]));
        Assert.False(MainWindow.IsZipDrop(["Demo.zip"]));
    }

    [Fact]
    public void UnknownLengthNeverDisplaysAnInventedPercentage()
    {
        Assert.Null(InstallProgress.Download(4096, -1).Percent);
        Assert.Null(InstallProgress.Download(0, 0).Percent);
        Assert.Equal(25, InstallProgress.Download(1024, 4096).Percent);
        Assert.Equal(100, InstallProgress.Download(4096, 4096).Percent);
        Assert.Contains("1 MB", InstallProgress.Download(1048576, -1).Message);
    }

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
    public void ClearForMod_RemovesAllFolderResultsOwnedByThatMod()
    {
        var center = new UpdateCenter();
        center.Set("legacy-folder", "Foo", new UpdateCheckResult { Success = true, UpdateAvailable = true });
        center.Set("Foo", "Foo", new UpdateCheckResult { Success = true, UpdateAvailable = true });
        center.Set("Bar", "Bar", new UpdateCheckResult { Success = true, UpdateAvailable = true });
        var changes = 0;
        center.Changed += () => changes++;

        center.ClearForMod("foo");

        Assert.Null(center.Get("legacy-folder"));
        Assert.Null(center.Get("Foo"));
        Assert.NotNull(center.Get("Bar"));
        Assert.Equal(1, center.UpdatableCount);
        Assert.Equal(1, changes);

        center.ClearForMod("foo");
        center.ClearForMod("");
        Assert.Equal(1, changes);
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
