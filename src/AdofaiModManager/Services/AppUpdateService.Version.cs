using System.Reflection;

namespace AdofaiModManager.Services;

// 第三方源的独立冒烟测试也需要同一套版本格式来生成请求头，但它不依赖桌面应用的更新流程。
public static partial class AppUpdateService
{
    /// <summary>保留补丁位（0.2.0），兼容历史四段版本号。</summary>
    public static string CurrentVersion => FormatVersion(Assembly.GetExecutingAssembly().GetName().Version);

    internal static string FormatVersion(Version? version)
    {
        if (version is null)
        {
            return "0.0";
        }

        var text = $"{version.Major}.{version.Minor}";

        // 有第四段时第三段必须保留：1.0.0.5 原来会被格式化成 "1.0.5"
        if (version.Build >= 0)
        {
            text += $".{version.Build}";
        }

        if (version.Revision > 0)
        {
            text += $".{version.Revision}";
        }

        return text;
    }
}
