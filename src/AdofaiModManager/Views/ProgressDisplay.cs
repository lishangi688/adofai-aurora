using System.Windows;
using System.Windows.Controls;
using AdofaiModManager.Services;

namespace AdofaiModManager.Views;

internal static class ProgressDisplay
{
    internal static void Show(ProgressBar bar, int? value = null, int maximum = 100)
    {
        // 系统关闭动画时，未知进度只显示阶段文字。
        bar.IsIndeterminate = value is null && Aurora.Motion.SpringMotion.Enabled;
        bar.Maximum = Math.Max(1, maximum);
        bar.Value = value ?? 0;
        bar.Visibility = value.HasValue || bar.IsIndeterminate ? Visibility.Visible : Visibility.Collapsed;
    }

    internal static IProgress<InstallProgress> Start(ProgressBar bar, Action<string> setMessage, string initial)
    {
        var progress = new InlineProgress<InstallProgress>(step =>
        {
            Show(bar, step.Percent);
            setMessage(step.Message);
        }, bar.Dispatcher);
        progress.Report(new(initial));
        return progress;
    }

    internal static void Finish(ProgressBar bar)
    {
        bar.Visibility = Visibility.Collapsed;
        bar.IsIndeterminate = false;
    }
}
