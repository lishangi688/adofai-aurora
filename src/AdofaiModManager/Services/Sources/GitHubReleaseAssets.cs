using System.Text.Json;

namespace AdofaiModManager.Services.Sources;

/// <summary>站点给出的 GitHub 标签页和直接绑定的仓库共用安装包选择规则。</summary>
internal static class GitHubReleaseAssets
{
    internal static (string ApiUrl, string Tag)? TagPage(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.Host != "github.com" || !uri.IsDefaultPort || uri.UserInfo.Length > 0) return null;

        var parts = uri.AbsolutePath.Trim('/').Split('/', 5);
        if (parts.Length != 5 || parts[2] != "releases" || parts[3] != "tag" ||
            parts[0].Length == 0 || parts[1].Length == 0) return null;

        var tag = Uri.UnescapeDataString(parts[4]);
        return ($"https://api.github.com/repos/{parts[0]}/{parts[1]}/releases/tags/{Uri.EscapeDataString(tag)}", tag);
    }

    internal static (string Name, string Url)? SelectZip(JsonElement release, string modId, string platform)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return null;

        // 不使用发布页的排列顺序。优先当前平台，再用 Mod 名区分同一仓库的多个项目。
        // 同分时可能是不同架构或完整包与精简包，交给用户选择，不猜测。
        (string Name, string Url)? best = null;
        var bestScore = -1;
        foreach (var item in assets.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var name = Json.Text(item, "name");
            var url = Json.Text(item, "browser_download_url");
            if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                ModLoaderHeuristics.LooksLikeMelonLoader(name) ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) continue;

            var tokens = name.ToLowerInvariant().Split(['_', '-', '.', ' ', '(', ')', '[', ']'], StringSplitOptions.RemoveEmptyEntries);
            var windows = tokens.Any(t => t is "windows" or "win" or "win32" or "win64" or "winx64");
            var linux = tokens.Any(t => t is "linux" or "linux64");
            var matches = platform == "windows" ? windows : platform == "linux" && linux;
            if (!matches && (windows || linux || tokens.Any(t => t is "mac" or "macos" or "osx" or "darwin" or "android")))
                continue;

            var score = (matches ? 2 : 0) + (name.Contains(modId, StringComparison.OrdinalIgnoreCase) ? 1 : 0);
            if (score > bestScore)
            {
                best = (name, url);
                bestScore = score;
            }
            else if (score == bestScore)
            {
                best = null;
            }
        }
        return best;
    }
}
