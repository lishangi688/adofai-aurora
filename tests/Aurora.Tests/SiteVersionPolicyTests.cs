using AdofaiModManager.Models;
using Xunit;

namespace AdofaiModManager.Tests;

public sealed class SiteVersionPolicyTests
{
    private static ModVersion Version(string id, DateTime? published = null, string? fileName = null) => new()
    {
        VersionId = id,
        PublishedAt = published,
        Files =
        [
            new ModVersionFile
            {
                Id = id,
                Name = fileName ?? $"LevelLibrary_v{id}.zip",
                Loaders = ["unitymodmanager"],
            },
        ],
    };

    private static ModDetail Detail(string slug, string? latest, params ModVersion[] versions) => new()
    {
        Slug = slug,
        ResourceType = "MOD",
        LatestVersion = latest is null ? null : new ModLatestVersion { VersionId = latest },
        Versions = [.. versions],
    };

    [Fact]
    public void LevelLibrary_ModVersionsComeBeforeResourcePacks_AndNoVersionIsRemoved()
    {
        var detail = Detail(
            "mod-levellibrary",
            "3.4-170",
            Version("0023", new DateTime(2026, 12, 19, 20, 56, 0, DateTimeKind.Utc)),
            Version("3.4-170", new DateTime(2026, 12, 20, 14, 53, 0, DateTimeKind.Utc)),
            Version("5.2.0.1314.0063", new DateTime(2026, 9, 24, 17, 46, 0, DateTimeKind.Utc)),
            Version("3.4-169", new DateTime(2026, 12, 19, 20, 53, 0, DateTimeKind.Utc)),
            Version("0022", new DateTime(2026, 12, 15, 7, 59, 0, DateTimeKind.Utc)),
            Version("4.19.17", new DateTime(2026, 9, 6, 8, 37, 0, DateTimeKind.Utc)));

        var ordered = SiteVersionPolicy.OrderForDisplay(detail);
        var ids = ordered.Select(v => v.VersionId).ToList();

        Assert.Equal(6, ids.Count);
        Assert.Equal("3.4-170", ids[0]);
        Assert.True(ids.IndexOf("5.2.0.1314.0063") < ids.IndexOf("0023"));
        Assert.True(ids.IndexOf("4.19.17") < ids.IndexOf("0023"));
        Assert.True(ids.IndexOf("3.4-169") < ids.IndexOf("0022"));
        Assert.True(ids.IndexOf("0023") < ids.IndexOf("0022"));
    }

    [Fact]
    public void LevelLibrary_LatestResourcePack_DoesNotBecomeDefaultOrUpdateVersion()
    {
        var detail = Detail(
            "mod-levellibrary",
            "0023",
            Version("0023", new DateTime(2026, 12, 19, 20, 56, 0, DateTimeKind.Utc)),
            Version("3.4-170", new DateTime(2026, 12, 20, 14, 53, 0, DateTimeKind.Utc)),
            Version("5.2.0.1314.0063", new DateTime(2026, 9, 24, 17, 46, 0, DateTimeKind.Utc)),
            Version("0022", new DateTime(2026, 12, 15, 7, 59, 0, DateTimeKind.Utc)));

        Assert.Equal("3.4-170", SiteVersionPolicy.PickDefaultVersion(detail)?.VersionId);
        Assert.Equal("3.4-170", detail.FindVersion()?.VersionId);
        Assert.Equal("3.4-170", SiteVersionPolicy.EffectiveLatestVersionId(detail));
        Assert.Equal("LevelLibrary_v3.4-170.zip", detail.PreferredFile?.Name);
        Assert.Contains(SiteVersionPolicy.OrderForDisplay(detail), v => v.VersionId == "0023");
        Assert.Contains(SiteVersionPolicy.OrderForDisplay(detail), v => v.VersionId == "0022");
        Assert.Contains(SiteVersionPolicy.OrderForDisplay(detail), v => v.VersionId == "5.2.0.1314.0063");
    }

    [Fact]
    public void LevelLibrary_DeclaredModLatestWinsOverHigherNumericOldVersions()
    {
        var detail = Detail(
            "mod-levellibrary",
            "3.4-170",
            Version("5.2.0.1314.0063", new DateTime(2026, 9, 24, 17, 46, 0, DateTimeKind.Utc)),
            Version("3.4-170", new DateTime(2026, 12, 20, 14, 53, 0, DateTimeKind.Utc)));

        Assert.Equal("3.4-170", SiteVersionPolicy.PickDefaultVersion(detail)?.VersionId);
        Assert.Equal("3.4-170", SiteVersionPolicy.EffectiveLatestVersionId(detail));
    }

    [Fact]
    public void LevelLibraryMissingOrDuplicateDeclaredVersionRequiresManualSelection()
    {
        var detail = Detail("mod-levellibrary", "v3.4-170", Version("3.4-169"), Version("0023"));
        Assert.Null(detail.FindVersion());
        detail.Versions.Add(Version("3.4-170"));
        Assert.Equal("3.4-170", detail.FindVersion()?.VersionId);
        detail.Versions.Add(Version("3.4-170"));
        Assert.Null(detail.FindVersion());
        Assert.NotNull(detail.FindVersion("0023"));
    }

    [Fact]
    public void LevelLibrary_WithOnlyResourcePacks_DoesNotAutoSelectPack()
    {
        var detail = Detail(
            "mod-levellibrary",
            "0023",
            Version("0023", new DateTime(2026, 12, 19)),
            Version("0022", new DateTime(2026, 12, 15)));

        Assert.Null(SiteVersionPolicy.PickDefaultVersion(detail));
        Assert.Null(detail.FindVersion());
        Assert.Null(SiteVersionPolicy.EffectiveLatestVersionId(detail));
        Assert.Null(detail.PreferredFile);
        Assert.Equal(2, SiteVersionPolicy.OrderForDisplay(detail).Count);
    }

    [Fact]
    public void OtherMods_KeepOriginalVersionOrderAndPreferredFile()
    {
        var detail = Detail(
            "mod-other",
            "3.4-170",
            Version("3.4-170"),
            Version("0023"),
            Version("5.2.0.1314.0063"));

        var ordered = SiteVersionPolicy.OrderForDisplay(detail);
        Assert.Equal(["0023", "5.2.0.1314.0063", "3.4-170"], ordered.Select(v => v.VersionId));
        Assert.Equal("3.4-170", SiteVersionPolicy.PickDefaultVersion(detail)?.VersionId);
        Assert.Equal("3.4-170", detail.FindVersion()?.VersionId);
        Assert.Equal("3.4-170", SiteVersionPolicy.EffectiveLatestVersionId(detail));
        Assert.Equal("LevelLibrary_v3.4-170.zip", detail.PreferredFile?.Name);
    }

    [Fact]
    public void LevelLibrary_IdentityComparison_HandlesHyphenAndHistoricalVersions()
    {
        var detail = Detail(
            "mod-levellibrary",
            "3.4-170",
            Version("0023"),
            Version("3.4-170"),
            Version("3.4-169"),
            Version("5.2.0.1314.0063"));

        Assert.False(SiteVersionPolicy.IsRemoteNewer("3.4-170", "3.4-170", detail));
        Assert.True(SiteVersionPolicy.IsRemoteNewer("3.4-169", "3.4-170", detail));
        Assert.True(SiteVersionPolicy.IsRemoteNewer("5.2.0.1314.0063", "3.4-170", detail));
    }

    [Theory]
    [InlineData("mod-levellibrary", "MOD", "0023", true)]
    [InlineData("mod-levellibrary", "MOD", "0001", true)]
    [InlineData("mod-levellibrary", "MOD", "3.4-170", false)]
    [InlineData("mod-levellibrary", "MOD", "5.2.0.1314.0063", false)]
    [InlineData("mod-other", "MOD", "0023", false)]
    [InlineData("mod-levellibrary", "RESOURCE", "0023", false)]
    [InlineData("mod-levellibrary", "MOD", null, false)]
    public void ResourcePackDetectionIsTargetedToLevelLibraryMods(
        string slug, string resourceType, string? versionId, bool expected) =>
        Assert.Equal(expected, SiteVersionPolicy.IsResourcePack(slug, resourceType, versionId));
}
