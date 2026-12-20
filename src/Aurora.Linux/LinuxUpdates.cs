using System.Security.Cryptography;
using System.Text.Json;
using AdofaiModManager.Services;

namespace AdofaiModManager.Linux;

/// <summary>仅接受 Aurora 官方发布页的 Linux 包。下载并校验后交给用户，不执行安装脚本。</summary>
internal static class LinuxUpdates
{
    private const string Checksums = "SHA256SUMS.txt";
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(30),
            MaxResponseContentBufferSize = 4 * 1024 * 1024,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Aurora/{AppUpdateService.CurrentVersion}");
        return client;
    }

    private static bool NewerVersion(string version) =>
        Version.TryParse(version, out var parsed) && parsed.ToString() == version &&
        KernelService.CompareVersions(version, AppUpdateService.CurrentVersion) > 0;

    private static string PackageName(string version) => $"Aurora-{version}-linux-x64.tar.gz";

    private static string AssetUrl(string version, string fileName) =>
        $"{AppUpdateService.ReleasesPageUrl}/download/v{version}/{fileName}";

    internal static Task<AppUpdateInfo?> CheckAsync(CancellationToken ct) => CheckAsync(Http, ct);

    internal static async Task<AppUpdateInfo?> CheckAsync(HttpClient http, CancellationToken ct)
    {
        // 最新的 Windows 版可能没有 Linux 包，按版本挑选同时提供校验文件的正式发布。
        var api = $"https://api.github.com/repos/{AppUpdateService.GitHubOwner}/{AppUpdateService.GitHubRepo}/releases?per_page=100";
        using var releases = JsonDocument.Parse(await http.GetStringAsync(api, ct));
        string? latest = null;
        foreach (var release in releases.RootElement.EnumerateArray())
        {
            if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) continue;
            var tag = release.GetProperty("tag_name").GetString();
            if (tag == null || !tag.StartsWith('v') || !NewerVersion(tag[1..])) continue;
            var version = tag[1..];
            if (latest != null && KernelService.CompareVersions(version, latest) <= 0) continue;

            var assets = release.GetProperty("assets").EnumerateArray()
                .Select(asset => asset.GetProperty("name").GetString()).ToHashSet(StringComparer.Ordinal);
            if (assets.Contains(PackageName(version)) && assets.Contains(Checksums)) latest = version;
        }
        if (latest == null) return null;

        // 不接受 API 返回的任意链接或文件路径。只用规范化的数字版本号拼出同一标签下的两个 URL。
        var fileName = PackageName(latest);
        var sums = await http.GetStringAsync(AssetUrl(latest, Checksums), ct);
        var hashes = sums.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ', 2, StringSplitOptions.TrimEntries))
            .Where(parts => parts.Length == 2 && (parts[1] == fileName || parts[1] == "*" + fileName))
            .Select(parts => parts[0]).ToArray();
        if (hashes.Length != 1 || !ValidHash(hashes[0]))
            throw new InvalidDataException($"SHA256SUMS.txt 未提供唯一有效的 {fileName} 校验值。");

        return new AppUpdateInfo(latest, "GitHub", $"{AppUpdateService.ReleasesPageUrl}/tag/v{latest}",
            DownloadUrl: AssetUrl(latest, fileName), FileName: fileName, Sha256: hashes[0]);
    }

    private static bool ValidHash(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);

    internal static Task<string> DownloadAsync(AppUpdateInfo info, string directory, CancellationToken ct) =>
        DownloadAsync(Http, info, directory, ct);

    internal static async Task<string> DownloadAsync(HttpClient http, AppUpdateInfo info, string directory, CancellationToken ct)
    {
        var name = PackageName(info.Version);
        var url = AssetUrl(info.Version, name);
        if (!NewerVersion(info.Version) || info.FileName != name || info.DownloadUrl != url || !ValidHash(info.Sha256))
            throw new InvalidDataException("Linux 更新包信息无效，请重新检查更新。");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();

        // 同一目录内先写临时文件，核对实际落盘内容后再改名。现有下载无论是否同版都不覆盖。
        var temporary = Path.Combine(directory, $".aurora-{Guid.NewGuid():N}.part");
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            bufferSize: 81920, useAsync: true);
        try
        {
            await using (output)
            {
                await response.Content.CopyToAsync(output, timeout.Token);
                output.Position = 0;
                var actual = Convert.ToHexString(await SHA256.HashDataAsync(output, timeout.Token));
                if (!actual.Equals(info.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("下载内容与 GitHub 发布的 SHA256 校验值不一致，已丢弃本次下载。");
            }

            timeout.Token.ThrowIfCancellationRequested();
            var target = Path.Combine(directory, name);
            if (Path.Exists(target))
                target = Path.Combine(directory, $"Aurora-{info.Version}-linux-x64-{Guid.NewGuid():N}.tar.gz");
            File.Move(temporary, target);
            return target;
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }
}
