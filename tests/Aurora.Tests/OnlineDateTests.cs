using AdofaiModManager.Models;
using AdofaiModManager.Services.Sources;
using Xunit;

namespace AdofaiModManager.Tests;

public class OnlineDateTests
{
    private static readonly DateTime Time = new(2026, 1, 1, 23, 10, 0, DateTimeKind.Utc);

    [Fact]
    public void ListUsesLatestReleaseInsteadOfResourcePublication()
    {
        var item = new ModListItem { PublishedAt = Time.AddDays(-2) };
        Assert.Null(item.ListDate);
        item.UpdatedAt = Time.AddDays(-1);
        Assert.Equal("更新", item.ListDate!.Action);
        item.LatestVersion = new() { PublishedAt = Time };
        Assert.Equal($"发布 {Time.ToLocalTime():yyyy-MM-dd}", item.ListDate!.Label);
        Assert.Contains(Time.ToLocalTime().ToString("HH:mm:ss"), item.ListDate.Tooltip);
    }

    [Theory]
    [InlineData("tuf", "上传", "发布")]
    [InlineData("modrift", "更新", "创建")]
    [InlineData("modlist", "更新", "创建")]
    public void RemoteVersionKeepsItsOwnDate(string source, string listAction, string versionAction)
    {
        var mod = new RemoteMod(source, "1", "demo", "Demo", null, null, null, [], "1", null, 0, 0, null,
            Time.AddDays(1), ModLoader.Unknown);
        Assert.Equal(listAction, RemoteCatalog.ToListItem(mod).ListDate!.Action);
        RemoteVersion old = new("0", null, null, false, [], null);
        var current = old with { VersionId = "1", PublishedAt = source == "tuf" ? Time : null,
            CreatedAt = source == "tuf" ? null : Time };
        var versions = RemoteCatalog.ToDetail(new(mod, null, (RemoteVersion[])[current, old])).Versions;
        Assert.Equal(new ModDate(versionAction, Time), versions[0].VersionDate);
        Assert.Null(versions[1].VersionDate);
    }
}
