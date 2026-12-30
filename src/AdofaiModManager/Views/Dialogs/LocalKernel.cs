using System.Windows;
using AdofaiModManager.Services;

namespace AdofaiModManager.Views.Dialogs;

/// <summary>本地 UMM 压缩包的核对、询问和部署。拖放、「UMM 环境」和首次向导共用，避免某个入口漏掉核对。</summary>
internal static class LocalKernel
{
    internal enum Decision { Cancel, Install, ModsOnly }

    /// <summary>核对结果不是官方原版时询问用户；官方原版直接返回 Install，由调用方决定要不要确认。</summary>
    /// <param name="detail">附在说明后面的内容，例如目标实例和文件列表</param>
    /// <param name="hasMods">同时拖入了 Mod，可以只装 Mod</param>
    internal static Decision Ask(FrameworkElement owner, LocalPackage package, KernelVerdict verdict,
        string detail = "", bool hasMods = false)
    {
        if (verdict.Trust == KernelTrust.Official) return Decision.Install;
        var mismatch = verdict.Trust == KernelTrust.Mismatch;
        var message = mismatch
            ? $"「{package.FileName}」标明是 UMM {package.Version}，但和作者发布的文件不同，可能被修改、重新打包或下载不完整。\n\n"
              + "UMM 会加载到游戏进程中，Aurora 不会安装这个文件。请从官方页面重新下载。"
            : verdict.Trust == KernelTrust.Conflict
            ? $"「{package.FileName}」与 {verdict.Match!.Source} 收录的 UMM {package.Version} 一致，但和作者在官方页面发布的同版本文件不同。\n\n"
              + "可能是资源站收录有误，或作者重新上传过。建议从官方页面下载。"
            : $"「{package.FileName}」是 UMM {package.Version}，"
              + (verdict.Online ? "但可信来源还没有收录这个版本，" : "但现在无法联网核对，")
              + "不能确认它是不是作者发布的原版。\n\n如果是从 UMM 官方页面下载的，可以继续安装。";
        var choice = ConfirmDialog.Ask(owner, mismatch ? "UMM 文件与官方版本不一致" : verdict.Trust == KernelTrust.Conflict ? "UMM 文件来源不一致" : "无法核实 UMM 文件",
            message + detail, mismatch ? "打开下载页" : "仍然安装", hasMods ? "只安装 Mod" : null);
        if (choice == ConfirmDialog.Choice.Other) return Decision.ModsOnly;
        if (choice != ConfirmDialog.Choice.Confirm) return Decision.Cancel;
        if (!mismatch) return Decision.Install;
        try { ExternalLinks.Open(KernelVerifier.DownloadPage); }
        catch (Exception ex) { AppPaths.AppendDebugLog($"[kernel] 无法打开下载页：{ex.Message}"); }
        return Decision.Cancel;
    }

    /// <summary>导入并部署。带上核对时的哈希，确认期间文件被替换也不会装错。</summary>
    internal static Task<InstallResult> InstallAsync(LoaderService loader, LocalPackage package, KernelVerdict verdict) =>
        Task.Run(async () =>
        {
            try
            {
                var kernel = new KernelService(loader);
                var (imported, message) = await kernel.ImportAsync(package.Path, allowLocalFile: true, sha256: verdict.Sha256);
                return imported is null ? new InstallResult(false, message) : kernel.Deploy(imported);
            }
            catch (Exception ex)
            {
                AppPaths.AppendDebugLog($"[kernel] 本地 UMM 安装失败：{ex}");
                return new InstallResult(false, ex.Message);
            }
        });

    /// <summary>「UMM 环境」和首次向导的「导入本地 ZIP」。返回 null 表示用户取消。</summary>
    internal static async Task<InstallResult?> ImportAsync(FrameworkElement owner, LoaderService loader, string file)
    {
        var package = await Task.Run(() => LocalPackage.Inspect(file));
        if (package.Kind != LocalPackageKind.Kernel)
            return new(false, package.Kind == LocalPackageKind.Mod
                ? "这是一个 Mod，请到「已安装」页安装。"
                : package.Error ?? "这不是 UnityModManager 压缩包。");
        KernelVerdict verdict;
        try { verdict = await KernelVerifier.VerifyAsync(package); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            return new(false, $"无法读取 UMM 压缩包：{ex.Message}");
        }
        if (Ask(owner, package, verdict) != Decision.Install) return null;
        var result = await InstallAsync(loader, package, verdict);
        return result.Success && verdict.Trust == KernelTrust.Official
            ? result with { Message = result.Message + verdict.Confirmation }
            : result;
    }
}
