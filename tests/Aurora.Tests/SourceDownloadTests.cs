using AdofaiModManager.Services.Sources;
using Xunit;

namespace AdofaiModManager.Tests;

public class SourceDownloadTests
{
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
