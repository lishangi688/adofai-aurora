using System.IO;
using System.IO.Compression;
using AdofaiModManager.Models;
using AdofaiModManager.Services;
using Xunit;

namespace AdofaiModManager.Tests;

public sealed class KernelCacheTests
{
    private static KernelService Kernels(TestGame game) =>
        new(new LoaderService(game.Root), Path.Combine(game.Root, "kernels"));

    [Theory]
    [InlineData("broken")]
    [InlineData("missing")]
    [InlineData("invalid")]
    [InlineData("traversal")]
    [InlineData("canceled")]
    public async Task FailedRefresh_PreservesCachedKernelAndCleansStaging(string failure)
    {
        using var game = new TestGame();
        var service = Kernels(game);
        var target = Directory.CreateDirectory(Path.Combine(service.KernelsRoot, "2.0")).FullName;
        File.WriteAllText(Path.Combine(target, "kernel.json"), """{"version":"2.0"}""");
        var oldDll = Path.Combine(target, "UnityModManager.dll");
        File.Copy(Path.Combine(service.BundledPath, "UnityModManager.dll"), oldDll);
        var before = ModService.ComputeSha256(oldDll);
        var file = Path.Combine(game.Root, "kernel.zip");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        if (failure == "broken") File.WriteAllText(file, "corrupt");
        else
        {
            using var zip = ZipFile.Open(file, ZipArchiveMode.Create);
            if (failure == "invalid") zip.CreateEntry("UnityModManager.dll");
            if (failure == "traversal")
            {
                zip.CreateEntryFromFile(oldDll, "UnityModManager.dll");
                zip.CreateEntry(@"..\escaped.txt");
            }
            if (failure == "canceled")
            {
                zip.CreateEntryFromFile(oldDll, "UnityModManager.dll");
                cancel.Cancel();
            }
        }

        var release = new KernelRelease { Version = "2.0", DownloadUrl = file };
        var (kernel, _) = await service.DownloadAsync(release, cancel.Token, allowLocalFile: true);

        Assert.Null(kernel);
        Assert.Equal(before, ModService.ComputeSha256(oldDll));
        Assert.Equal(target, service.FindLocal("2.0")?.Directory);
        Assert.Equal([target], Directory.GetDirectories(service.KernelsRoot));
        Assert.Empty(Directory.GetFiles(service.KernelsRoot));
    }

    [Fact]
    public async Task Import_UsesAssemblyVersionWithoutOverwritingUnrelatedRelease()
    {
        using var game = new TestGame();
        var service = Kernels(game);
        var existing = Directory.CreateDirectory(Path.Combine(service.KernelsRoot, "1.2.3")).FullName;
        var marker = Path.Combine(existing, "keep.txt");
        File.WriteAllText(marker, "mine");
        var file = Path.Combine(game.Root, "package.zip");
        var bundled = Path.Combine(service.BundledPath, "UnityModManager.dll");
        var version = System.Reflection.AssemblyName.GetAssemblyName(bundled).Version!.ToString();
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
            zip.CreateEntryFromFile(bundled, @"UMM\UnityModManager.dll");

        var (kernel, message) = await service.ImportAsync(file, "1.2.3",
            TestContext.Current.CancellationToken, allowLocalFile: true);

        Assert.True(kernel != null, message);
        Assert.Equal(version, kernel.Version);
        Assert.Equal(Path.Combine(service.KernelsRoot, version), kernel.Directory);
        Assert.Equal("mine", File.ReadAllText(marker));
        Assert.True(File.Exists(Path.Combine(kernel.Directory, "UnityModManager.dll")));
        Assert.Equal(2, Directory.GetDirectories(service.KernelsRoot).Length);
    }
}
