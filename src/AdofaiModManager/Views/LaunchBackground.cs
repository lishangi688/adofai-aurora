using Microsoft.UI.Xaml.Media;
using AdofaiModManager.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using AdofaiModManager.Services;

namespace AdofaiModManager.Views;

/// <summary>启动页和设置只共享静态图，播放器的生命周期由各自的页面管理。</summary>
internal static class LaunchBackground
{
    private static readonly BackgroundStore Store = new(AppServices.Settings.ConfigDirectory);
    private static readonly ImageBrush Default = BrushFor(new BitmapImage(
        new Uri("ms-appx:///Assets/aurora.jpg")));
    private static Task? _initialization;
    internal static BackgroundAsset? Asset { get; private set; }
    internal static ImageBrush Current { get; private set; } = Default;
    internal static bool IsCustom => Asset != null;
    internal static bool InvalidFile { get; private set; }
    internal static bool PlaybackFailed { get; private set; }
    internal static event Action? Changed;

    internal static Task InitializeAsync() => _initialization ??= LoadAsync();

    private static async Task LoadAsync()
    {
        try
        {
            Asset = await Task.Run(Store.Load);
            if (Asset != null) Current = BrushFor(PixelImageConverter.ToBitmap(Asset.Poster)!);
        }
        catch (Exception ex)
        {
            InvalidFile = true;
            AppPaths.AppendDebugLog($"读取启动页背景失败：{ex}");
        }
        Changed?.Invoke();
    }

    internal static async Task SetAsync(string? source)
    {
        await InitializeAsync();
        var previous = Asset;
        if (source == null) Store.Reset();
        Asset = source == null ? null : await Store.ImportAsync(source);
        Current = Asset == null ? Default : BrushFor(PixelImageConverter.ToBitmap(Asset.Poster)!);
        InvalidFile = PlaybackFailed = false;
        Changed?.Invoke();
        await BackgroundStore.DeleteMotionAsync(previous?.MotionPath);
    }

    internal static void FallBack(Exception ex)
    {
        PlaybackFailed = true;
        AppPaths.AppendDebugLog($"动态背景播放失败，使用静态预览：{ex}");
        Changed?.Invoke();
    }

    private static ImageBrush BrushFor(ImageSource image) =>
        new() { ImageSource = image, Stretch = Stretch.UniformToFill };
}
