using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace AdofaiModManager.Controls;

/// <summary>没有文本、图片或状态时折叠对应区域，避免列表里留下空行。</summary>
public sealed partial class PresenceConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, string language)
    {
        var present = value switch
        {
            null => false,
            string text => !string.IsNullOrWhiteSpace(text),
            bool flag => flag,
            _ => true
        };
        if (parameter is "Inverse") present = !present;
        return present ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException("可见性为单向绑定。");
}
