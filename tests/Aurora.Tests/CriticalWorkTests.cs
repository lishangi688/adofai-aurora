using AdofaiModManager.Services;
using Xunit;

namespace AdofaiModManager.Tests;

public sealed class CriticalWorkTests
{
    [Fact]
    public void PortableHandoffRefusesActiveWritesAndReleasesOnLaunchFailure()
    {
        using (CriticalWork.Begin("写入"))
        {
            var denied = AppSelfUpdater.HandoffPortable(() => throw new Exception("不应启动脚本"));
            Assert.False(denied.ShouldExit);
            Assert.False(CriticalWork.Exiting);
        }

        var failed = AppSelfUpdater.HandoffPortable(() =>
        {
            Assert.True(CriticalWork.Exiting);
            Assert.Null(CriticalWork.TryReserveExit());
            Assert.Null(CriticalWork.TryBegin("并发写入"));
            return new(false, "启动失败");
        });
        Assert.False(failed.Success);
        Assert.False(CriticalWork.Exiting);
        Assert.Throws<InvalidOperationException>(() => AppSelfUpdater.HandoffPortable(() => throw new InvalidOperationException()));
        using var retry = CriticalWork.TryBegin("重新写入");
        Assert.NotNull(retry);
    }

    [Fact]
    public void ReservedExitPreventsChangesToExistingModsAndNewInstalls()
    {
        using var game = new TestGame();
        game.AddMod("Demo", "Demo", "1.0");
        var service = game.Mods();
        var mod = Assert.Single(service.Scan());
        var zip = game.MakeZip("Demo", "2.0");
        using (var exit = CriticalWork.TryReserveExit())
        {
            Assert.NotNull(exit);
            Assert.Equal(CriticalWork.ExitMessage, service.SetEnabled(mod, false).Message);
            Assert.Equal(CriticalWork.ExitMessage, service.Uninstall(mod).Message);
            Assert.Equal(CriticalWork.ExitMessage, service.InstallFromZip(zip).Message);
            Assert.Equal("1.0", Assert.Single(service.Scan()).Version);
        }
        Assert.True(service.InstallFromZip(zip).Success);
    }

    [Fact]
    public async Task InstallerSeesWritesUntilTheLastScopeIsDisposed()
    {
        using (var outer = CriticalWork.Begin("下载并安装 Mod"))
        {
            Assert.True(InstallerSeesWrites());
            using var inner = CriticalWork.Begin("写入文件");
            Assert.Equal("下载并安装 Mod", CriticalWork.Description);
            await Task.Run(outer.Dispose, TestContext.Current.CancellationToken);
            outer.Dispose();
            Assert.True(InstallerSeesWrites());
            Assert.True(CriticalWork.IsActive);
        }

        Assert.False(InstallerSeesWrites());
        Assert.False(CriticalWork.IsActive);
    }

    private static bool InstallerSeesWrites()
    {
        var busy = Mutex.TryOpenExisting(CriticalWork.InstallerMutexName, out var marker);
        marker?.Dispose();
        return busy;
    }
}
