using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI;

namespace AdofaiModManager.Services;

internal static class ThemeService
{
    public const string System = "System";
    public const string Light = "Light";
    public const string Dark = "Dark";

    internal static ElementTheme Resolve(string? setting) => setting?.Trim().ToLowerInvariant() switch
    {
        "light" => ElementTheme.Light,
        "dark" => ElementTheme.Dark,
        _ => ElementTheme.Default
    };

    internal static void Apply(string? setting, Window window)
    {
        // Default 会自动跟随系统。标题栏按钮位于 XAML 树外，需要单独同步前景色。
        var root = (FrameworkElement)window.Content;
        root.RequestedTheme = Resolve(setting);
        UpdateCaption(window, root.ActualTheme);
    }

    internal static void TrackNoticeTheme(InfoBar bar)
    {
        // 缓存页面不在可视树中时，InfoBar 严重性状态下的画刷有可能错过主题更改。
        // 只在主题确实改变时重建这一个模板。保留消息、严重性、关闭状态及辅助功能通知。
        ElementTheme? applied = null;
        void SyncTheme()
        {
            if (!bar.IsLoaded || applied == bar.ActualTheme) return;
            var previous = applied;
            applied = bar.ActualTheme;
            if (previous == null || bar.Template == null) return;

            var template = bar.Template;
            bar.Template = null;
            bar.Template = template;
            bar.ApplyTemplate();
        }
        bar.Loaded += (_, _) => SyncTheme();
        bar.ActualThemeChanged += (_, _) => bar.DispatcherQueue.TryEnqueue(SyncTheme);
    }

    internal static void UpdateCaption(Window window, ElementTheme theme)
    {
        var title = window.AppWindow.TitleBar;
        bool dark = theme == ElementTheme.Dark;
        title.ButtonForegroundColor = dark ? Colors.White : Colors.Black;
        title.ButtonInactiveForegroundColor = dark ? Colors.LightGray : Colors.DimGray;
        title.ButtonBackgroundColor = title.ButtonInactiveBackgroundColor = Colors.Transparent;
        title.ButtonHoverBackgroundColor = dark ? Color.FromArgb(31, 255, 255, 255) : Color.FromArgb(22, 0, 0, 0);
        title.ButtonHoverForegroundColor = title.ButtonForegroundColor;
    }
}
