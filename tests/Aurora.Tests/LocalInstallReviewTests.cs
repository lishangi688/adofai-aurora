using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using AdofaiModManager.Models;
using AdofaiModManager.Services;
using AdofaiModManager.Views.Dialogs;
using Xunit;

namespace AdofaiModManager.Tests;

/// <summary>PR #29 审查意见的回归测试。</summary>
public sealed class LocalInstallReviewTests
{
    /// <summary>0.32.5～0.33.4 内置的官方 winhttp_x64.dll。</summary>
    private static string OldProxy => Path.Combine(AppContext.BaseDirectory, "Fixtures", "winhttp_x64-0.33.3.dll");

    private static KernelService Kernels(TestGame game) =>
        new(new LoaderService(game.Root), Path.Combine(game.Root, "kernels"));

    private static void WriteUmm(string path, string version)
    {
        var name = new AssemblyName("UnityModManager") { Version = new Version(version) };
        var assembly = new PersistedAssemblyBuilder(name, typeof(object).Assembly);
        assembly.DefineDynamicModule("UnityModManager");
        assembly.Save(path);
    }

    private static KernelInfo MakeKernel(TestGame game, string version)
    {
        var dir = Directory.CreateDirectory(Path.Combine(game.Root, "source-" + version)).FullName;
        WriteUmm(Path.Combine(dir, "UnityModManager.dll"), version);
        File.Copy(OldProxy, Path.Combine(dir, "winhttp_x64.dll"), true);
        return new KernelInfo { Version = version, Directory = dir, Source = "downloaded" };
    }

    /// <summary>早期版本部署的 UMM：代理是旧的官方文件，没有哈希记录。</summary>
    private static LoaderService MakeEarlyInstall(TestGame game)
    {
        var loader = new LoaderService(game.Root);
        Directory.CreateDirectory(loader.LoaderPath);
        WriteUmm(Path.Combine(loader.LoaderPath, "UnityModManager.dll"), "0.33.3.0");
        File.Copy(OldProxy, loader.WinhttpPath);
        File.WriteAllText(loader.DoorstopConfigPath,
            "[General]\nenabled = true\ntarget_assembly = A Dance of Fire and Ice_Data\\Managed\\UnityModManager\\UnityModManager.dll\n");
        return loader;
    }

    [Fact]
    public void EarlyInstallWithoutRecord_UpgradesAndRollsBack()
    {
        using var game = new TestGame();
        var loader = MakeEarlyInstall(game);
        var service = Kernels(game);
        Assert.True(loader.Detect().IsInstalled);

        Assert.True(service.Deploy(service.GetBundled()!).Success);
        Assert.Empty(Directory.GetFiles(game.Root, "*.amm-backup*"));

        var result = service.Rollback();
        Assert.True(result.Success, result.Message);
        Assert.Equal("0.33.3.0", service.GetDeployedVersion());
        Assert.Equal(ModService.ComputeSha256(OldProxy), ModService.ComputeSha256(loader.WinhttpPath));
    }

    [Fact]
    public void EarlyInstall_UnknownProxyIsStillForeign()
    {
        using var game = new TestGame();
        var loader = MakeEarlyInstall(game);
        File.WriteAllText(loader.WinhttpPath, "third-party");
        Assert.False(loader.Detect().IsInstalled);
        Assert.True(Kernels(game).Deploy(MakeKernel(game, "1.0.0.0")).Success);
        Assert.Single(Directory.GetFiles(game.Root, "winhttp.dll.amm-backup*"));
    }

    [Fact]
    public void Rollback_AfterDowngrade_RestoresPreviousVersion()
    {
        using var game = new TestGame();
        var service = Kernels(game);
        Assert.True(service.Deploy(MakeKernel(game, "9.2.0.0")).Success);
        var older = MakeKernel(game, "9.1.0.0");
        Assert.True(service.Deploy(older).Success);
        Assert.True(service.Deploy(older).Success); // 重装同一版本不影响回滚目标

        Assert.True(service.Rollback().Success);
        Assert.Equal("9.2.0.0", service.GetDeployedVersion());
        Assert.True(service.Rollback().Success);
        Assert.Equal("9.1.0.0", service.GetDeployedVersion());
    }

    [Fact]
    public void RollbackHistory_IsKeptPerGameDirectory()
    {
        using var game = new TestGame();
        using var other = new TestGame();
        var shared = Path.Combine(game.Root, "kernels");
        var first = new KernelService(new LoaderService(game.Root), shared);
        var second = new KernelService(new LoaderService(other.Root), shared);
        first.Deploy(MakeKernel(game, "9.2.0.0"));
        first.Deploy(MakeKernel(game, "9.1.0.0"));
        second.Deploy(MakeKernel(game, "9.0.0.0"));
        second.Deploy(MakeKernel(game, "9.1.0.0"));
        Assert.Equal("9.2.0.0", first.GetRollbackTarget()!.Version);
        Assert.Equal("9.0.0.0", second.GetRollbackTarget()!.Version);
    }

    [Theory]
    [InlineData("1.9.0", "1.10.0", "1.10.0")]
    [InlineData("2.1.2", "2.1.2_hotfix1", null)]
    [InlineData("1.0.0-beta", "1.0.0", null)]
    [InlineData("1.0", "1.0", null)]
    public void Newest_DoesNotDependOnDropOrder(string a, string b, string? expected)
    {
        LocalPackage Make(string v) => new($"D:\\{v}.zip", LocalPackageKind.Mod, "Demo", "Demo", v);
        LocalPackage x = Make(a), y = Make(b);
        Assert.Equal(expected, LocalPackage.Newest([x, y])?.Version);
        Assert.Equal(expected, LocalPackage.Newest([y, x])?.Version);
    }

    [Fact]
    public async Task KernelZipRemovedAfterInspection_FailsWithoutThrowing()
    {
        using var game = new TestGame();
        var package = new LocalPackage(Path.Combine(game.Root, "gone.zip"), LocalPackageKind.Kernel, "UnityModManager", "UnityModManager", "0.34.2");
        await Assert.ThrowsAsync<FileNotFoundException>(() => KernelVerifier.VerifyAsync(package));
        var result = await LocalKernel.InstallAsync(new LoaderService(game.Root), package, new(KernelTrust.Unknown, new string('a', 64)));
        Assert.False(result.Success);
        Assert.False(File.Exists(new LoaderService(game.Root).WinhttpPath));
    }

    [Fact]
    public void Summary_StaysShort_AndKeepsEverythingInDetails()
    {
        Assert.Equal(("坏文件\n已安装 A。", (string?)null), MainWindow.Summarize(["坏文件"], ["已安装 A。"]));
        var failures = Enumerable.Range(1, 20).Select(i => $"失败 {i}：{new string('x', 300)}").ToList();
        var installed = Enumerable.Range(1, 30).Select(i => $"已安装 {i}").ToList();
        var (message, details) = MainWindow.Summarize(failures, installed);
        Assert.Equal(5, message.Split('\n').Length);
        Assert.All(message.Split('\n'), line => Assert.True(line.Length <= 161));
        Assert.Contains("还有 17 个未安装", message);
        Assert.Equal(50, details!.Split('\n').Length);
    }
}
