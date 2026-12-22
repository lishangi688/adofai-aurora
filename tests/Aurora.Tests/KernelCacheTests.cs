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
        File.Copy(Path.Combine(service.BundledPath, "winhttp_x64.dll"), Path.Combine(target, "winhttp_x64.dll"));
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
        var bundledProxy = Path.Combine(service.BundledPath, "winhttp_x64.dll");
        var version = System.Reflection.AssemblyName.GetAssemblyName(bundled).Version!.ToString();
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(bundled, @"UMM\UnityModManager.dll");
            zip.CreateEntryFromFile(bundledProxy, @"UMM\winhttp_x64.dll");
        }

        var (kernel, message) = await service.ImportAsync(file, "1.2.3",
            TestContext.Current.CancellationToken, allowLocalFile: true);

        Assert.True(kernel != null, message);
        Assert.Equal(version, kernel.Version);
        Assert.Equal(Path.Combine(service.KernelsRoot, version), kernel.Directory);
        Assert.Equal("mine", File.ReadAllText(marker));
        Assert.True(File.Exists(Path.Combine(kernel.Directory, "UnityModManager.dll")));
        Assert.Equal(2, Directory.GetDirectories(service.KernelsRoot).Length);
    }

    [Fact]
    public async Task IncompleteKernelWithValidDllButMissingProxy_PreservesExistingCache()
    {
        using var game = new TestGame();
        var service = Kernels(game);
        var bundled = Path.Combine(service.BundledPath, "UnityModManager.dll");
        var version = System.Reflection.AssemblyName.GetAssemblyName(bundled).Version!.ToString();
        var existing = Directory.CreateDirectory(Path.Combine(service.KernelsRoot, version)).FullName;
        var marker = Path.Combine(existing, "keep.txt");
        File.WriteAllText(marker, "old-cache");
        var file = Path.Combine(game.Root, "incomplete.zip");
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
            zip.CreateEntryFromFile(bundled, "UnityModManager.dll");

        var (kernel, message) = await service.ImportAsync(file, "2.0", TestContext.Current.CancellationToken, allowLocalFile: true);

        Assert.Null(kernel);
        Assert.Contains("注入组件", message);
        Assert.Equal("old-cache", File.ReadAllText(marker));
        Assert.Single(Directory.GetDirectories(service.KernelsRoot));
    }

    [Fact]
    public void KernelBackupAfterInterruptedCommit_IsRecovered()
    {
        using var game = new TestGame();
        var service = Kernels(game);
        var backup = Directory.CreateDirectory(Path.Combine(service.KernelsRoot, ".aurora-old-interrupted")).FullName;
        File.WriteAllText(Path.Combine(backup, "kernel.json"), """{"version":"2.0","name":"UnityModManager"}""");
        File.Copy(Path.Combine(service.BundledPath, "UnityModManager.dll"), Path.Combine(backup, "UnityModManager.dll"));
        File.Copy(Path.Combine(service.BundledPath, "winhttp_x64.dll"), Path.Combine(backup, "winhttp_x64.dll"));

        var found = service.FindLocal("2.0");

        Assert.NotNull(found);
        Assert.Equal(Path.Combine(service.KernelsRoot, "2.0"), found!.Directory);
        Assert.False(Directory.Exists(backup));
    }

    [Fact]
    public void KernelBackupRecovery_IsolatesIncompleteTargetInsteadOfDeletingBackup()
    {
        using var game = new TestGame();
        var service = Kernels(game);
        var target = Directory.CreateDirectory(Path.Combine(service.KernelsRoot, "2.0")).FullName;
        File.WriteAllText(Path.Combine(target, "kernel.json"), """{"version":"2.0"}""");
        var backup = Directory.CreateDirectory(Path.Combine(service.KernelsRoot, ".aurora-old-interrupted")).FullName;
        File.WriteAllText(Path.Combine(backup, "kernel.json"), """{"version":"2.0"}""");
        File.Copy(Path.Combine(service.BundledPath, "UnityModManager.dll"), Path.Combine(backup, "UnityModManager.dll"));
        File.Copy(Path.Combine(service.BundledPath, "winhttp_x64.dll"), Path.Combine(backup, "winhttp_x64.dll"));

        var found = service.FindLocal("2.0");

        Assert.NotNull(found);
        Assert.True(File.Exists(Path.Combine(found!.Directory, "UnityModManager.dll")));
        Assert.True(File.Exists(Path.Combine(found.Directory, "winhttp_x64.dll")));
        Assert.Single(Directory.GetDirectories(service.KernelsRoot, ".aurora-recovered-*"));
        Assert.False(Directory.Exists(backup));
    }

    [Fact]
    public void KernelBackupRecovery_IsolatesDeployableTargetWithBrokenMetadata()
    {
        using var game = new TestGame();
        var service = Kernels(game);
        var target = Directory.CreateDirectory(Path.Combine(service.KernelsRoot, "2.0")).FullName;
        File.WriteAllText(Path.Combine(target, "kernel.json"), "{broken");
        File.Copy(Path.Combine(service.BundledPath, "UnityModManager.dll"), Path.Combine(target, "UnityModManager.dll"));
        File.Copy(Path.Combine(service.BundledPath, "winhttp_x64.dll"), Path.Combine(target, "winhttp_x64.dll"));
        var backup = Directory.CreateDirectory(Path.Combine(service.KernelsRoot, ".aurora-old-interrupted")).FullName;
        File.WriteAllText(Path.Combine(backup, "kernel.json"), """{"version":"2.0"}""");
        File.Copy(Path.Combine(service.BundledPath, "UnityModManager.dll"), Path.Combine(backup, "UnityModManager.dll"));
        File.Copy(Path.Combine(service.BundledPath, "winhttp_x64.dll"), Path.Combine(backup, "winhttp_x64.dll"));

        var found = service.FindLocal("2.0");

        Assert.NotNull(found);
        Assert.Equal("2.0", found!.Version);
        Assert.Single(Directory.GetDirectories(service.KernelsRoot, ".aurora-recovered-*"));
    }

    [Fact]
    public async Task ZeroByteProxy_IsRejectedAndKeepsExistingCache()
    {
        using var game = new TestGame();
        var service = Kernels(game);
        var bundled = Path.Combine(service.BundledPath, "UnityModManager.dll");
        var version = System.Reflection.AssemblyName.GetAssemblyName(bundled).Version!.ToString();
        var existing = Directory.CreateDirectory(Path.Combine(service.KernelsRoot, version)).FullName;
        var marker = Path.Combine(existing, "keep.txt");
        File.WriteAllText(marker, "old-cache");
        var file = Path.Combine(game.Root, "empty-proxy.zip");
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(bundled, "UnityModManager.dll");
            zip.CreateEntry("winhttp_x64.dll");
        }

        var (kernel, message) = await service.ImportAsync(file, "2.0", TestContext.Current.CancellationToken, allowLocalFile: true);

        Assert.Null(kernel);
        Assert.Contains("注入组件", message);
        Assert.Equal("old-cache", File.ReadAllText(marker));
    }

    [Fact]
    public void SnapshotDeployed_DoesNotCreateIncompleteSnapshot()
    {
        using var game = new TestGame();
        var loader = new LoaderService(game.Root);
        var service = Kernels(game);
        var bundled = service.GetBundled();
        Assert.NotNull(bundled);
        Assert.True(service.Deploy(bundled!).Success);
        File.WriteAllText(loader.WinhttpPath, "third-party-proxy");

        service.SnapshotDeployed();

        Assert.True(!Directory.Exists(service.KernelsRoot) ||
                    Directory.GetDirectories(service.KernelsRoot).Length == 0);
    }
}
