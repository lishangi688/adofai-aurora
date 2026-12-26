using System.IO;
using System.Net.Http;

namespace AdofaiModManager.Services;

/// <summary>解析、校验、安装和未知长度的传输只报告实际进展，不估算百分比。</summary>
public readonly record struct InstallProgress(string Message, int? Percent = null)
{
    // 长度已知时每 1% 更新一次，否则每接收 256 KiB 更新一次。
    private static long DownloadStep(long received, long total) => total > 0
        ? (long)Math.Clamp(received * 100d / total, 0, 100) : received / (256 * 1024);

    internal static InstallProgress Download(long received, long total, string? version = null)
    {
        var title = version is null ? "正在下载" : $"正在下载 v{version}";
        if (total <= 0) return new($"{title}…　{Size(received)}");
        var percent = (int)DownloadStep(received, total);
        return new($"{title} {percent}%（{Size(received)} / {Size(total)}）", percent);
    }

    private static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1048576 => $"{bytes / 1024d:0.#} KB",
        _ => $"{bytes / 1048576d:0.##} MB",
    };

    internal static async Task SaveAsync(HttpContent content, string path, IProgress<InstallProgress>? progress,
        CancellationToken ct, string? version = null)
    {
        var total = content.Headers.ContentLength ?? -1;
        await using var source = await content.ReadAsStreamAsync(ct);
        await using var target = File.Create(path);
        var buffer = new byte[81920];
        long received = 0, reported = 0;
        progress?.Report(Download(0, total, version));
        int count;
        while ((count = await source.ReadAsync(buffer, ct)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, count), ct);
            received += count;
            if (DownloadStep(received, total) == DownloadStep(reported, total)) continue;
            reported = received;
            progress?.Report(Download(received, total, version));
        }
        if (total <= 0 && received != reported) progress?.Report(Download(received, total, version));
    }
}
