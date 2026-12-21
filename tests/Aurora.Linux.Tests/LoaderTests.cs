using System.Diagnostics;
using System.Xml.Linq;
using AdofaiModManager.Services;
using Xunit;

namespace AdofaiModManager.Tests;

public sealed class LoaderTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("aurora-loader-");

    public void Dispose() => _root.Delete(true);

    private LoaderService CreateGame(bool proton = false)
    {
        var game = _root.CreateSubdirectory("游戏 A Dance of Fire and Ice").FullName;
        var executable = proton ? "A Dance of Fire and Ice.exe" : "ADanceOfFireAndIce";
        File.WriteAllText(Path.Combine(game, executable), "");
        var loader = new LoaderService(game);
        Directory.CreateDirectory(loader.ManagedPath);
        return loader;
    }

    private KernelService Kernels(LoaderService loader) => new(loader, Path.Combine(_root.FullName, "kernels"));

    [Fact]
    public void ProtonRepair_PreservesReplacementProxyAndRecognizesForeignTarget()
    {
        var loader = CreateGame(proton: true);
        var kernels = Kernels(loader);
        Assert.True(kernels.Deploy(kernels.GetBundled()!).Success);
        File.WriteAllText(loader.WinhttpPath, "other-proxy");
        Assert.False(loader.Detect().IsInstalled);
        Assert.True(loader.Detect().IsPartial);
        Assert.True(kernels.Deploy(kernels.GetBundled()!).Success);
        Assert.Equal("other-proxy", File.ReadAllText(loader.WinhttpPath + ".amm-backup"));
        const string custom = "; UnityModManager disabled\ntarget_assembly = BepInEx/core/BepInEx.Preloader.dll";
        File.WriteAllText(loader.DoorstopConfigPath, custom);

        Assert.False(loader.Detect().IsInstalled);
        Assert.True(loader.Uninstall().Success);
        Assert.Equal("other-proxy", File.ReadAllText(loader.WinhttpPath));
        Assert.Equal(custom, File.ReadAllText(loader.DoorstopConfigPath));
        Assert.False(loader.Detect().IsPartial);
    }

    [Fact]
    public void NativeDeployRepairAndRemovalLeaveOtherLoadersAlone()
    {
        var loader = CreateGame();
        var other = new[] { "winhttp.dll", "doorstop_config.ini", "run.sh", "libdoorstop.so" };
        foreach (var name in other)
        {
            File.WriteAllText(Path.Combine(loader.GamePath, name), "other loader");
        }

        var kernels = Kernels(loader);
        Assert.False(loader.Detect().IsPartial);
        Assert.True(loader.IsNativeLinux);
        var result = kernels.Deploy(kernels.GetBundled()!);
        Assert.True(result.Success, result.Message);
        Assert.Contains("sh ./aurora-umm.sh %command%", result.Message);
        Assert.True(loader.Detect().IsInstalled);
        Assert.True(loader.Detect().NativeLibraryExists);
        Assert.False(loader.Detect().WinhttpExists);
        Assert.Equal("ADanceOfFireAndIce_Data", loader.DataFolderName);
        var config = Path.Combine(loader.LoaderPath, "Config.xml");
        Assert.Equal("ADanceOfFireAndIce", XDocument.Load(config).Root!.Element("GameExe")?.Value);
        Assert.Equal(loader.LoaderPath, new ModService(loader.GamePath).LoaderPath);

        // 必须能从只含托管组件的旧备份恢复原生部署，不能把根目录中的其他代理一起打包。
        File.Delete(loader.NativeLibraryPath);
        Assert.True(loader.Detect().IsPartial);
        kernels.SnapshotDeployed();
        var snapshot = Assert.Single(Directory.GetDirectories(kernels.KernelsRoot));
        Assert.False(File.Exists(Path.Combine(snapshot, "winhttp_x64.dll")));
        File.WriteAllText(config, "<Config Name=\"custom\"/>");
        var settings = new ModService(loader.GamePath).Params;
        settings.SetEnabled("ExampleMod", false);
        Assert.True(loader.DeployFromDirectory(snapshot).Success);
        Assert.True(loader.Detect().IsInstalled);
        Assert.Equal("<Config Name=\"custom\"/>", File.ReadAllText(config));
        Assert.True(loader.Uninstall().Success);
        Assert.False(File.Exists(loader.DoorstopConfigPath));
        Assert.False(File.Exists(loader.NativeLibraryPath));
        Assert.False(loader.Detect().IsInstalled);
        Assert.False(loader.Detect().IsPartial);
        Assert.False(settings.IsEnabled("ExampleMod"));
        Assert.Equal("<Config Name=\"custom\"/>", File.ReadAllText(config));
        foreach (var name in other)
        {
            Assert.Equal("other loader", File.ReadAllText(Path.Combine(loader.GamePath, name)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeLaunchUsesDoorstopOnlyForGameAndPreservesArguments(bool throughSteam)
    {
        var loader = CreateGame();
        // 用脚本代替游戏，检查变量、参数、实际库加载情况。不会启动 Steam 或用户自己的游戏。
        File.WriteAllText(loader.ExecutablePath, """
            #!/bin/sh
            printf '%s\n' "$DOORSTOP_ENABLED" "$DOORSTOP_TARGET_ASSEMBLY" "$1" "$2"
            grep -q '/UnityModManager/libdoorstop.so' "/proc/$$/maps"
            """.ReplaceLineEndings("\n"));
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        Assert.Throws<IOException>(() => loader.DirectStartInfo());
        File.SetUnixFileMode(loader.ExecutablePath, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        Assert.Equal(loader.ExecutablePath, loader.DirectStartInfo().FileName);

        var kernels = Kernels(loader);
        var deployed = kernels.Deploy(kernels.GetBundled()!);
        Assert.True(deployed.Success, deployed.Message);
        var start = loader.DirectStartInfo();
        Assert.Equal("/bin/sh", start.FileName);
        Assert.Equal("./aurora-umm.sh", start.ArgumentList[0]);
        if (throughSteam)
        {
            // 模拟 Steam 在实际游戏命令之前添加外部程序，该进程不应继承游戏的 Doorstop 设置。
            start.ArgumentList.Clear();
            start.ArgumentList.Add("./aurora-umm.sh");
            start.ArgumentList.Add("/bin/sh");
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("test -z \"$DOORSTOP_TARGET_ASSEMBLY\" && exec \"$@\"");
            start.ArgumentList.Add("SteamLaunch");
            start.ArgumentList.Add(loader.ExecutablePath);
        }

        start.Environment.Remove("DOORSTOP_TARGET_ASSEMBLY");
        start.ArgumentList.Add("玩家 参数");
        start.ArgumentList.Add("a'$b");
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var errors = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal("", await errors);
        Assert.Equal(0, process.ExitCode);
        Assert.Equal($"1\n{loader.LoaderPath}/UnityModManager.dll\n玩家 参数\na'$b\n", await output);
    }

    [Fact]
    public void ProtonDeploysWindowsProxyAndRequiresSteam()
    {
        var loader = CreateGame(proton: true);
        Assert.False(loader.IsNativeLinux);
        Assert.Equal("A Dance of Fire and Ice_Data", loader.DataFolderName);
        Assert.Throws<InvalidOperationException>(() => loader.LaunchGameDirectly());
        var kernels = Kernels(loader);
        var result = kernels.Deploy(kernels.GetBundled()!);
        Assert.True(result.Success, result.Message);
        Assert.Contains("WINEDLLOVERRIDES=\"winhttp=n,b\" %command%", result.Message);
        Assert.True(loader.Detect().IsInstalled);
        Assert.True(loader.Detect().WinhttpExists);
        Assert.False(File.Exists(loader.NativeLibraryPath));
        Assert.Contains(@"A Dance of Fire and Ice_Data\Managed\UnityModManager\UnityModManager.dll",
            File.ReadAllText(loader.DoorstopConfigPath));
        Assert.True(loader.Uninstall().Success);
        Assert.False(loader.Detect().IsInstalled);
        Assert.False(Directory.Exists(loader.LoaderPath));
    }

    [Fact]
    public void ProtonCanUseNativeSnapshotWithoutReusingItsLinuxLaunchSettings()
    {
        var native = CreateGame();
        var kernels = Kernels(native);
        var result = kernels.Deploy(kernels.GetBundled()!);
        Assert.True(result.Success, result.Message);
        kernels.SnapshotDeployed();
        var snapshot = Assert.Single(Directory.GetDirectories(kernels.KernelsRoot));
        File.Delete(native.ExecutablePath);
        var proton = CreateGame(proton: true);
        result = proton.DeployFromDirectory(snapshot);
        Assert.True(result.Success, result.Message);
        Assert.True(proton.Detect().IsInstalled);
        var config = Path.Combine(proton.LoaderPath, "Config.xml");
        Assert.Equal("A Dance of Fire and Ice.exe", XDocument.Load(config).Root!.Element("GameExe")?.Value);
        Assert.True(File.Exists(native.DoorstopConfigPath));
        Assert.True(File.Exists(native.NativeLibraryPath));
    }

    [Fact]
    public void ForeignScriptAndLinkedLoaderDirectoryAreNotTouched()
    {
        var loader = CreateGame();
        var bundled = Kernels(loader).BundledPath;
        File.WriteAllText(loader.DoorstopConfigPath, "custom");
        Assert.False(loader.DeployFromDirectory(bundled).Success);
        Assert.False(loader.Uninstall().Success);
        Assert.Equal("custom", File.ReadAllText(loader.DoorstopConfigPath));
        Assert.False(Directory.Exists(loader.LoaderPath));
        File.Delete(loader.DoorstopConfigPath);

        var outside = _root.CreateSubdirectory("outside").FullName;
        Directory.CreateSymbolicLink(loader.LoaderPath, outside);
        Assert.False(loader.DeployFromDirectory(bundled).Success);
        Assert.False(loader.Uninstall().Success);
        Assert.Empty(Directory.GetFileSystemEntries(outside));
    }

    [Fact]
    public void IncompleteKernelDoesNotReplaceInstalledComponents()
    {
        var loader = CreateGame();
        var kernels = Kernels(loader);
        var result = kernels.Deploy(kernels.GetBundled()!);
        Assert.True(result.Success, result.Message);
        var version = kernels.GetDeployedVersion();
        var incomplete = _root.CreateSubdirectory("incomplete").FullName;
        File.WriteAllText(Path.Combine(incomplete, "UnityModManager.dll"), "partial");
        result = loader.DeployFromDirectory(incomplete);
        Assert.False(result.Success);
        Assert.Contains("0Harmony.dll", result.Message);
        Assert.Equal(version, kernels.GetDeployedVersion());
        File.Delete(Path.Combine(loader.LoaderPath, "dnlib.dll"));
        Assert.True(loader.Detect().IsPartial);
        Assert.False(loader.Detect().IsInstalled);
    }

    [Fact]
    public void Il2CppIsRejectedBeforeDeployment()
    {
        var loader = CreateGame();
        File.WriteAllText(Path.Combine(loader.GamePath, "libil2cpp.so"), "");
        var result = loader.DeployFromDirectory(Kernels(loader).BundledPath);
        Assert.False(result.Success);
        Assert.Contains("IL2CPP", result.Message);
        Assert.False(Directory.Exists(loader.LoaderPath));
        Assert.False(File.Exists(loader.DoorstopConfigPath));
    }
}
