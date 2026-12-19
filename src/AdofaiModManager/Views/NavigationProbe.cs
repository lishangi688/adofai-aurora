#if AURORA_PROBE
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AdofaiModManager.Services;

namespace AdofaiModManager.Views;

// 不订阅 CompositionTarget.Rendering，不主动要求 WPF 连续出帧。
internal sealed class NavigationProbe
{
    private readonly Window _window;
    private readonly Frame _host;
    private readonly TranslateTransform _indicator;
    private readonly DispatcherTimer _end = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(750) };
    private readonly Stopwatch _clock = new();
    private readonly StringBuilder _line = new();
    private readonly List<double> _steps = new(128);
    private readonly Dictionary<DispatcherOperation, double> _work = [];
    private double _lastY;
    private int _gc;
    private int _longTasks;
    private double _maxTask;
    private bool _layout;
    private bool _awaitRender;

    internal NavigationProbe(Window window, Border indicator, Frame host)
    {
        _window = window;
        _host = host;
        _indicator = (TranslateTransform)indicator.RenderTransform;
        _end.Tick += (_, _) => Finish("end");
        window.Closed += (_, _) => Finish("closed");
    }

    internal void Begin(int id, string target, bool cached, bool checking)
    {
        Finish("interrupted");
        if (!AppPaths.DiagnosticLogEnabled) return;
        _clock.Restart();
        _line.Clear().Append($"[nav] {DateTime.Now:HH:mm:ss.fff} pid={Environment.ProcessId} #{id} {target} cached={cached} checking={checking} startupCheck={AppServices.Settings.Settings.CheckUpdatesOnStartup} ");
        var source = PresentationSource.FromVisual(_window) as HwndSource;
        _line.Append($"tier={RenderCapability.Tier >> 16} mode={source?.CompositionTarget?.RenderMode} active={_window.IsActive} size={_window.ActualWidth:F0}x{_window.ActualHeight:F0} dpi={VisualTreeHelper.GetDpi(_window).PixelsPerInchX:F0}");
        _gc = GC.CollectionCount(0);
        _steps.Clear();
        _lastY = _indicator.Y;
        _layout = false;
        _awaitRender = false;
        _longTasks = 0;
        _maxTask = 0;
        _indicator.Changed += Sample;
        _host.LayoutUpdated += Layout;
        _window.Dispatcher.Hooks.OperationStarted += Started;
        _window.Dispatcher.Hooks.OperationCompleted += Completed;
        _end.Start();
    }

    internal void Mark(string name)
    {
        if (!_clock.IsRunning) return;
        _line.Append($" {name}={_clock.Elapsed.TotalMilliseconds:F1}");
        if (name is "exitScheduled" or "navigate")
            _line.Append($" pool={ThreadPool.ThreadCount}/{ThreadPool.PendingWorkItemCount}");
        if (name == "entered") _layout = true;
    }

    private void Layout(object? sender, EventArgs args)
    {
        if (!_layout) return;
        _layout = false;
        Mark("layout");
        _awaitRender = true;
    }

    private void Sample(object? sender, EventArgs args)
    {
        if (_indicator.Y == _lastY || _steps.Count >= 256) return;
        _lastY = _indicator.Y;
        _steps.Add(_clock.Elapsed.TotalMilliseconds);
    }

    private void Started(object? sender, DispatcherHookEventArgs e) => _work[e.Operation] = _clock.Elapsed.TotalMilliseconds;

    private void Completed(object? sender, DispatcherHookEventArgs e)
    {
        if (!_work.Remove(e.Operation, out var start)) return;
        var duration = _clock.Elapsed.TotalMilliseconds - start;
        if (_awaitRender && e.Operation.Priority == DispatcherPriority.Render)
        {
            _awaitRender = false;
            Mark("renderDone");
        }
        _maxTask = Math.Max(_maxTask, duration);
        if (duration >= 12 && _longTasks++ < 10)
            _line.Append($" slow={e.Operation.Priority}@{start:F1}+{duration:F1}");
    }

    private void Finish(string reason)
    {
        if (!_clock.IsRunning) return;
        _clock.Stop();
        _end.Stop();
        _window.Dispatcher.Hooks.OperationStarted -= Started;
        _window.Dispatcher.Hooks.OperationCompleted -= Completed;
        _work.Clear();
        _indicator.Changed -= Sample;
        _host.LayoutUpdated -= Layout;
        _line.Append($" {reason}={_clock.Elapsed.TotalMilliseconds:F1} maxTask={_maxTask:F1} gc={GC.CollectionCount(0)-_gc} railMs=");
        foreach (var t in _steps) _line.Append($"{t:F1},");
        var text = _line.ToString();
        _ = Task.Run(() => AppPaths.AppendDebugLog(text));
    }
}
#endif
