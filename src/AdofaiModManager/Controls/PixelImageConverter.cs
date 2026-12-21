using System.Runtime.InteropServices.WindowsRuntime;
using AdofaiModManager.Models;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media.Imaging;

namespace AdofaiModManager.Controls;

/// <summary>只在可见行被绑定到界面时创建位图，列表卸载后允许图形资源回收。</summary>
public sealed partial class PixelImageConverter : IValueConverter
{
    internal static WriteableBitmap? ToBitmap(PixelImage? image)
    {
        if (image == null) return null;
        var bitmap = new WriteableBitmap(image.PixelWidth, image.PixelHeight);
        using var buffer = bitmap.PixelBuffer.AsStream();
        buffer.Write(image.Pixels);
        bitmap.Invalidate();
        return bitmap;
    }

    public object? Convert(object value, Type targetType, object parameter, string language) =>
        ToBitmap(value as PixelImage);

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException("图标为单向绑定。");
}
