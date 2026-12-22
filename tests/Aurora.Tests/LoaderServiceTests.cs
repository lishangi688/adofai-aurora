using System.IO;
using AdofaiModManager.Services;
using Xunit;

namespace AdofaiModManager.Tests;

/// <summary>F4 / F9：部署与卸载加载器时不破坏其它加载器（BepInEx 等）。</summary>
public sealed class LoaderServiceTests
{
    private const string BepInExConfig = "[General]\nenabled=true\ntarget_assembly=BepInEx/core/BepInEx.Preloader.dll\n";

    [Fact]
    public void Uninstall_PreservesReplacementProxyEvenWhenUmmConfigRemains()
    {
        using var game = new TestGame();
        var loader = new LoaderService(game.Root);
        Assert.True(loader.DeployFromDirectory(MakeKernel(game)).Success);
        File.WriteAllText(loader.WinhttpPath, "other-proxy");

        Assert.True(loader.Uninstall().Success);
        Assert.Equal("other-proxy", File.ReadAllText(loader.WinhttpPath));
    }

    [Fact]
    public void ForeignConfigMentioningUmmInComment_IsBackedUpAndRestored()
    {
        using var game = new TestGame();
        var loader = new LoaderService(game.Root);
        var custom = "; UnityModManager disabled\n" + BepInExConfig;
        File.WriteAllText(loader.DoorstopConfigPath, custom);
        File.WriteAllText(loader.WinhttpPath, "other-proxy");

        Assert.True(loader.DeployFromDirectory(MakeKernel(game)).Success);
        Assert.True(loader.Uninstall().Success);
        Assert.Equal(custom, File.ReadAllText(loader.DoorstopConfigPath));
        Assert.Equal("other-proxy", File.ReadAllText(loader.WinhttpPath));
    }

    /// <summary>造一个最小的内核目录（内容是占位文本，只测文件流转）。</summary>
    private static string MakeKernel(TestGame game, string winhttp = "umm-winhttp", bool withWinhttp = true)
    {
        var dir = Path.Combine(game.Root, "kernel-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "UnityModManager.dll"), "umm");
        if (withWinhttp)
        {
            File.WriteAllBytes(Path.Combine(dir, "winhttp_x64.dll"), MinimalPe(is64: true, seed: winhttp.Length));
        }

        return dir;
    }

    private static byte[] MinimalPe(bool is64, int seed, ushort? machineOverride = null)
    {
        var bytes = new byte[256];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(bytes, 0x3C);
        bytes[0x80] = (byte)'P';
        bytes[0x81] = (byte)'E';
        var machine = machineOverride ?? (ushort)(is64 ? 0x8664 : 0x14C);
        bytes[0x84] = (byte)(machine & 0xff);
        bytes[0x85] = (byte)(machine >> 8);
        bytes[0x86] = (byte)seed;
        return bytes;
    }

    [Fact]
    public void Arm64Proxy_IsRejectedForX64Game()
    {
        using var game = new TestGame();
        var loader = new LoaderService(game.Root);
        var dir = Path.Combine(game.Root, "arm64-kernel");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "UnityModManager.dll"), "umm");
        File.WriteAllBytes(Path.Combine(dir, "winhttp_x64.dll"), MinimalPe(true, 1, machineOverride: 0xAA64));

        var result = loader.DeployFromDirectory(dir);

        Assert.False(result.Success);
        Assert.Contains("无效", result.Message);
        Assert.False(Directory.Exists(loader.LoaderPath));
    }

    [Fact]
    public void BepInEx_BackedUpOnDeploy_RestoredOnUninstall()
    {
        using var game = new TestGame();
        var loader = new LoaderService(game.Root);
        File.WriteAllText(loader.WinhttpPath, "bepinex-winhttp");
        File.WriteAllText(loader.DoorstopConfigPath, BepInExConfig);

        var deploy = loader.DeployFromDirectory(MakeKernel(game));

        Assert.True(deploy.Success, deploy.Message);
        Assert.Contains("amm-backup", deploy.Message);
        Assert.Equal("bepinex-winhttp", File.ReadAllText(loader.WinhttpPath + ".amm-backup"));
        Assert.Equal(BepInExConfig, File.ReadAllText(loader.DoorstopConfigPath + ".amm-backup"));
        Assert.Equal(MinimalPe(true, "umm-winhttp".Length), File.ReadAllBytes(loader.WinhttpPath));
        Assert.Contains("UnityModManager", File.ReadAllText(loader.DoorstopConfigPath));

        var uninstall = loader.Uninstall();

        Assert.True(uninstall.Success, uninstall.Message);
        Assert.Equal("bepinex-winhttp", File.ReadAllText(loader.WinhttpPath));
        Assert.Equal(BepInExConfig, File.ReadAllText(loader.DoorstopConfigPath));
        Assert.False(File.Exists(loader.WinhttpPath + ".amm-backup"));
        Assert.False(File.Exists(loader.DoorstopConfigPath + ".amm-backup"));
        Assert.False(Directory.Exists(loader.LoaderPath));
    }

    /// <summary>非内置内核：卸载时靠部署时记下的哈希认出 winhttp 是 Aurora 装的。</summary>
    [Fact]
    public void NonBundledKernel_UninstallRemovesEverything()
    {
        using var game = new TestGame();
        var loader = new LoaderService(game.Root);

        var deploy = loader.DeployFromDirectory(MakeKernel(game, winhttp: "site-kernel-winhttp"));
        Assert.True(deploy.Success, deploy.Message);
        Assert.DoesNotContain("amm-backup", deploy.Message);

        loader.Uninstall();

        Assert.False(File.Exists(loader.WinhttpPath));
        Assert.False(File.Exists(loader.DoorstopConfigPath));
        Assert.False(Directory.Exists(loader.LoaderPath));
    }

    [Fact]
    public void Redeploy_DoesNotCreateBackups()
    {
        using var game = new TestGame();
        var loader = new LoaderService(game.Root);

        loader.DeployFromDirectory(MakeKernel(game));
        loader.DeployFromDirectory(MakeKernel(game, winhttp: "newer-winhttp"));

        Assert.Empty(Directory.GetFiles(game.Root, "*.amm-backup*"));
        Assert.Equal(MinimalPe(true, "newer-winhttp".Length), File.ReadAllBytes(loader.WinhttpPath));
    }

    [Fact]
    public void MultipleProxyReplacements_UninstallRestoresMostRecentBackup()
    {
        using var game = new TestGame();
        var loader = new LoaderService(game.Root);
        File.WriteAllText(loader.WinhttpPath, "proxy-A");
        File.WriteAllText(loader.DoorstopConfigPath, BepInExConfig);

        Assert.True(loader.DeployFromDirectory(MakeKernel(game)).Success);
        File.WriteAllText(loader.WinhttpPath, "proxy-B");
        var second = loader.DeployFromDirectory(MakeKernel(game, winhttp: "second-kernel"));
        Assert.True(second.Success, second.Message);

        var uninstall = loader.Uninstall();
        Assert.True(uninstall.Success, uninstall.Message);
        Assert.Equal("proxy-B", File.ReadAllText(loader.WinhttpPath));
        Assert.Equal(BepInExConfig, File.ReadAllText(loader.DoorstopConfigPath));
    }

    [Fact]
    public void ManifestBackupMissing_DoesNotFallbackToOldBaseBackup()
    {
        using var game = new TestGame();
        var loader = new LoaderService(game.Root);
        File.WriteAllText(loader.WinhttpPath, "proxy-A");
        Assert.True(loader.DeployFromDirectory(MakeKernel(game)).Success);
        File.WriteAllText(loader.WinhttpPath, "proxy-B");
        Assert.True(loader.DeployFromDirectory(MakeKernel(game, winhttp: "second-kernel")).Success);
        foreach (var file in Directory.GetFiles(game.Root, "winhttp.dll.amm-backup-*")) File.Delete(file);

        Assert.True(loader.Uninstall().Success);

        Assert.False(File.Exists(loader.WinhttpPath));
        Assert.True(File.Exists(loader.WinhttpPath + ".amm-backup"));
        Assert.True(File.Exists(Path.Combine(game.Root, "aurora-loader-backups.unresolved.json")));
    }

    [Fact]
    public void RestoredLatestBackup_DoesNotReAdoptOldHistoryOnNextCycle()
    {
        using var game = new TestGame();
        var loader = new LoaderService(game.Root);
        File.WriteAllText(loader.WinhttpPath, "proxy-A");
        Assert.True(loader.DeployFromDirectory(MakeKernel(game)).Success);
        File.WriteAllText(loader.WinhttpPath, "proxy-B");
        Assert.True(loader.DeployFromDirectory(MakeKernel(game, winhttp: "second-kernel")).Success);

        Assert.True(loader.Uninstall().Success);
        Assert.Equal("proxy-B", File.ReadAllText(loader.WinhttpPath));
        File.Delete(loader.WinhttpPath);

        Assert.True(loader.DeployFromDirectory(MakeKernel(game)).Success);
        Assert.True(loader.Uninstall().Success);
        Assert.False(File.Exists(loader.WinhttpPath));
    }

    [Fact]
    public void UnresolvedManifest_DoesNotRestoreOldBackupOnNextDeploymentCycle()
    {
        using var game = new TestGame();
        var loader = new LoaderService(game.Root);
        File.WriteAllText(loader.WinhttpPath, "proxy-A");
        Assert.True(loader.DeployFromDirectory(MakeKernel(game)).Success);
        File.WriteAllText(loader.WinhttpPath, "proxy-B");
        Assert.True(loader.DeployFromDirectory(MakeKernel(game, winhttp: "second-kernel")).Success);
        foreach (var file in Directory.GetFiles(game.Root, "winhttp.dll.amm-backup-*")) File.Delete(file);
        Assert.True(loader.Uninstall().Success);
        Assert.True(File.Exists(Path.Combine(game.Root, "aurora-loader-backups.unresolved.json")));

        Assert.True(loader.DeployFromDirectory(MakeKernel(game)).Success);
        Assert.True(loader.Uninstall().Success);

        Assert.False(File.Exists(loader.WinhttpPath));
    }

    /// <summary>旧版本没有哈希记录且代理被替换：不能仅凭 doorstop 指向 UMM 就删除代理。</summary>
    [Fact]
    public void LegacySetupWithoutMarker_UninstallPreservesReplacementProxy()
    {
        using var game = new TestGame();
        var loader = new LoaderService(game.Root);
        File.WriteAllText(loader.WinhttpPath, "other-proxy");
        File.WriteAllText(
            loader.DoorstopConfigPath,
            "[General]\nenabled = true\ntarget_assembly = A Dance of Fire and Ice_Data/Managed/UnityModManager/UnityModManager.dll\n");

        Assert.True(loader.Uninstall().Success);
        Assert.Equal("other-proxy", File.ReadAllText(loader.WinhttpPath));
    }

    /// <summary>F9：内核包缺注入组件时，游戏目录里什么都不写。</summary>
    [Fact]
    public void IncompleteKernel_RefusedBeforeAnyWrite()
    {
        using var game = new TestGame();
        var loader = new LoaderService(game.Root);

        var result = loader.DeployFromDirectory(MakeKernel(game, withWinhttp: false));

        Assert.False(result.Success);
        Assert.False(Directory.Exists(loader.LoaderPath));
        Assert.False(File.Exists(loader.WinhttpPath));
        Assert.False(File.Exists(loader.DoorstopConfigPath));
    }
}
