using Microsoft.UI.Dispatching;

namespace AdofaiModManager.Services;

internal static class UiDispatcher
{
    /// <summary>只阻塞调用方的后台线程，保证下一次进度或解码帧不会覆盖仍在使用的数据。</summary>
    internal static void InvokeOnUI(this DispatcherQueue queue, Action action, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (queue.HasThreadAccess)
        {
            action();
            return;
        }

        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.TryEnqueue(() =>
        {
            try
            {
                if (!token.IsCancellationRequested) action();
                completed.TrySetResult();
            }
            catch (Exception ex) { completed.TrySetException(ex); }
        })) return;
        completed.Task.WaitAsync(token).GetAwaiter().GetResult();
    }
}
