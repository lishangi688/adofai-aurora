using AdofaiModManager.Services;
using Xunit;

namespace AdofaiModManager.Tests;

public sealed class CriticalWorkTests
{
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
