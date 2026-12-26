using AdofaiModManager.Services;
using Xunit;

namespace AdofaiModManager.Tests;

public sealed class SingleInstanceTests
{
    [Fact]
    public async Task ActivationBeforeTheFirstWindowIsReadyIsNotLost()
    {
        var key = $"Aurora.Tests.{Guid.NewGuid():N}";
        using var primary = new SingleInstance(key);
        Assert.True(primary.IsPrimary);
        using (var second = new SingleInstance(key)) Assert.False(second.IsPrimary);

        var activation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        primary.Listen(() => activation.TrySetResult());
        await activation.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ImmediateRestartAfterActivationReleasesTheNamedEvent()
    {
        var key = $"Aurora.Tests.{Guid.NewGuid():N}";
        for (var i = 0; i < 100; i++)
        {
            using var owner = new SingleInstance(key);
            Assert.True(owner.IsPrimary);
            var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            owner.Listen(() => activated.TrySetResult());
            using (var second = new SingleInstance(key)) Assert.False(second.IsPrimary);
            await activated.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task RapidStartsHaveOneOwnerAndClosingAllowsRestart()
    {
        var key = $"Aurora.Tests.{Guid.NewGuid():N}";
        var starts = await Task.WhenAll(Enumerable.Range(0, 12)
            .Select(_ => Task.Run(() => new SingleInstance(key), TestContext.Current.CancellationToken)));
        try
        {
            var owner = Assert.Single(starts, instance => instance.IsPrimary);
            using var signals = new SemaphoreSlim(0);
            owner.Listen(() => signals.Release());
            var token = TestContext.Current.CancellationToken;
            Assert.True(await signals.WaitAsync(TimeSpan.FromSeconds(5), token));
            using var later = new SingleInstance(key);
            Assert.False(later.IsPrimary);
            Assert.True(await signals.WaitAsync(TimeSpan.FromSeconds(5), token));
        }
        finally
        {
            foreach (var start in starts) start.Dispose();
        }

        using var restarted = new SingleInstance(key);
        Assert.True(restarted.IsPrimary);
    }
}
