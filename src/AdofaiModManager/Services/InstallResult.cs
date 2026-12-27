namespace AdofaiModManager.Services;

/// <summary>一次操作（安装 / 卸载 / 启停）的结果。</summary>
public sealed record InstallResult(bool Success, string Message, string? ModId = null)
{
    // 仅下载入口不可用或传输失败允许换源。取消、校验失败、写入被拒和安装失败均应停止。
    internal bool CanRetryDownload { get; init; }
    internal static InstallResult DownloadFailed(string message) => new(false, message) { CanRetryDownload = true };
}
