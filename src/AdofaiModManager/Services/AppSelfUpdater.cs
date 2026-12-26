using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AdofaiModManager.Services;

/// <summary>自动更新准备/执行的结果。</summary>
public sealed record SelfUpdateResult(bool Success, string Message, bool ShouldExit = false);

/// <summary>
/// Aurora 自身更新：下载 → 校验 → 落地 → 交给外部完成替换。
///
/// 为什么要"退出后再替换"：
/// 正在运行的 exe/dll 被系统占用，没法直接覆盖自己。所以：
///   · 绿色版：解压到临时目录，由一个小脚本等 Aurora 退出后复制过去并重启（ShouldExit = true）；
///   · 安装版：下载并打开安装程序，由用户自己走安装向导，安装器负责关闭/重启 Aurora（ShouldExit = false）。
/// </summary>
public static class AppSelfUpdater
{
    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly SemaphoreSlim UpdateGate = new(1, 1);

    /// <summary>
    /// 下载并准备更新。
    /// 返回结果里的 <see cref="SelfUpdateResult.ShouldExit"/> 为 true 时，调用方应立即退出程序
    /// （绿色版要把"替换文件"交给外部脚本）；安装版则保持运行，由安装器负责关闭与重启。
    /// </summary>
    /// <param name="info">更新信息</param>
    /// <param name="distribution">当前是安装版还是绿色版</param>
    /// <param name="progress">当前阶段和可用的下载百分比。</param>
    public static async Task<SelfUpdateResult> ApplyAsync(
        AppUpdateInfo info,
        AppDistribution distribution,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (CriticalWork.Exiting || !UpdateGate.Wait(0)) return new(false, "Aurora 更新已在进行中。");
        string? workRoot = null;
        var handedOff = false;
        Process? installer = null;
        try
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            ct.ThrowIfCancellationRequested();
            var url = info.UrlFor(distribution);

            if (string.IsNullOrWhiteSpace(url))
            {
                return new SelfUpdateResult(false, "没有找到适合当前版本（安装版 / 绿色版）的下载文件，请手动下载。");
            }

            // 不复用同版本目录：旧进程的脚本/安装器可能还在读取文件。
            workRoot = Directory.CreateTempSubdirectory("aurora-update-").FullName;
            var packageDir = Path.Combine(workRoot, "package");
            var payloadDir = Path.Combine(workRoot, "payload");

            Directory.CreateDirectory(packageDir);
            Directory.CreateDirectory(payloadDir);

            var isInstaller = distribution == AppDistribution.Installed;

            // 使用检查阶段按安装形态选中的附件名，不能由签名链接的扩展名改变包类型。
            var fileName = ResolveFileName(info, url, isInstaller);
            if (fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                (!isInstaller || !AppUpdateService.IsSetupExecutable(fileName)))
                return new(false, "更新文件与当前安装形态不符，请手动下载。");

            var packagePath = Path.Combine(packageDir, SanitizeFileName(fileName));

            // 只有开发用的本地测试包允许走"本地文件"：远端（资源站 / GitHub）给出的地址一律当 URL，
            // 否则一个 \\host\share\x.zip 这样的值会让 File.Exists 去连 SMB 共享
            var verifyNote = string.Empty;

            if (info.IsLocalTestPackage)
            {
                progress?.Report(new($"正在读取本地更新包 v{info.Version} …"));
                File.Copy(url, packagePath, true);
            }
            else
            {
                if (!ExternalLinks.IsHttpUrl(url))
                {
                    return new SelfUpdateResult(false, "更新地址不是有效的网络地址，已中止。请到发布页手动下载。");
                }

                progress?.Report(new($"正在连接下载源 v{info.Version}…"));
                await DownloadAsync(url, packagePath, progress, info.Version, ct);

                // 资源站文件自带 SHA256：先按站点公布的哈希核对
                var siteHashVerified = false;
                if (!string.IsNullOrWhiteSpace(info.Sha256))
                {
                    progress?.Report(new("正在校验下载的文件…"));
                    var actual = ComputeSha256(packagePath);
                    if (!string.Equals(actual, info.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        TryDeleteDirectory(workRoot);
                        return new SelfUpdateResult(
                            false,
                            "校验失败：下载的文件与 ADOFAI Tools 公布的 SHA256 不一致，已中止更新（文件可能被篡改或下载不完整）。请到发布页手动下载。");
                    }

                    siteHashVerified = true;
                }

                // 再用 GitHub Release 里的 SHA256SUMS.txt 做独立核对
                progress?.Report(new("正在校验下载的文件…"));
                switch (await VerifyChecksumAsync(packagePath, info.Version, ct))
                {
                    case ChecksumResult.Mismatch:
                        TryDeleteDirectory(workRoot);
                        return new SelfUpdateResult(
                            false,
                            $"校验失败：下载的文件与 GitHub 发布页公布的 SHA256 不一致，已中止更新（文件可能被篡改或下载不完整）。请到发布页手动下载。");

                    case ChecksumResult.Unavailable:
                        verifyNote = siteHashVerified
                            ? "（已按 ADOFAI Tools 公布的 SHA256 校验）"
                            : "（未能从 GitHub 获取校验文件，本次未做哈希校验）";
                        break;
                }
            }

            // ---- 安装包：打开安装程序，交给用户走向导 ----
            ct.ThrowIfCancellationRequested();
            if (packagePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                if (!isInstaller) return new(false, "绿色版更新需要包含 Aurora 的 ZIP 文件。");
                progress?.Report(new("下载完成，正在打开安装程序…"));
                return WithNote(LaunchInstaller(packagePath, out installer), verifyNote);
            }

            // ---- 压缩包：解压出绿色版文件 ----
            progress?.Report(new("正在解压…"));
            var extracted = ExtractPackage(packagePath, payloadDir, out var manifestVersion, out var setupInside);
            ct.ThrowIfCancellationRequested();

            if (!string.IsNullOrWhiteSpace(manifestVersion) &&
                KernelService.CompareVersions(manifestVersion, info.Version) != 0)
            {
                return new SelfUpdateResult(
                    false,
                    $"压缩包里的版本（{manifestVersion}）与要更新的版本（{info.Version}）不一致，已中止。");
            }

            if (isInstaller)
            {
                // 安装版 + 只有合并包：把包里的安装器取出来，打开给用户装
                if (setupInside is null)
                {
                    return new SelfUpdateResult(false, "压缩包里没有找到安装程序，请手动下载安装。");
                }

                // 安装程序已经解压出来了，下载的压缩包（可能上百 MB）就没用了，顺手删掉
                TryDeleteDirectory(packageDir);

                progress?.Report(new("正在打开安装程序…"));
                return WithNote(LaunchInstaller(setupInside, out installer), verifyNote);
            }

            if (!extracted)
            {
                return new SelfUpdateResult(false, "压缩包里没有找到程序文件，已中止。");
            }

            if (AppPaths.DebugLogEnabled)
            {
                var top = Directory.Exists(payloadDir)
                    ? string.Join(", ", Directory.GetFiles(payloadDir).Take(6).Select(Path.GetFileName))
                    : "(无)";
                AppPaths.AppendDebugLog($"[selfupdate] 解压到 {payloadDir}，顶层文件示例：{top}");
            }

            // ---- 绿色版：写更新脚本，等 Aurora 退出后替换并重启 ----
            progress?.Report(new("准备替换文件…"));
            ct.ThrowIfCancellationRequested();
            var result = HandoffPortable(() => LaunchPortableUpdater(payloadDir, AppContext.BaseDirectory, workRoot));
            handedOff = result.ShouldExit;
            return WithNote(result, verifyNote);
        }
        catch (OperationCanceledException)
        {
            return new SelfUpdateResult(false, ct.IsCancellationRequested ? "更新已取消。" : "更新下载超时，请稍后重试。");
        }
        catch (Exception ex)
        {
            return new SelfUpdateResult(false, $"更新失败：{ex.Message}");
        }
        finally
        {
            if (installer != null) _ = ReleaseAfterInstallerAsync(installer, workRoot!);
            else if (!handedOff)
            {
                if (workRoot != null) TryDeleteDirectory(workRoot);
                UpdateGate.Release();
            }
            // 绿色版交接成功后，更新锁和写入保护一直保留到进程退出。
        }
    }

    internal static SelfUpdateResult HandoffPortable(Func<SelfUpdateResult> launch)
    {
        var reservation = CriticalWork.TryReserveExit();
        if (reservation == null) return new(false, "正在写入游戏目录或准备重启，请等待操作完成后再更新。");
        try
        {
            var result = launch();
            if (result.ShouldExit) reservation = null;
            return result;
        }
        finally { reservation?.Dispose(); }
    }

    private static async Task ReleaseAfterInstallerAsync(Process installer, string workRoot)
    {
        try
        {
            await installer.WaitForExitAsync();
            TryDeleteDirectory(workRoot);
        }
        catch (InvalidOperationException) { /* 无法确认安装器状态，保留它的文件。 */ }
        finally
        {
            installer.Dispose();
            UpdateGate.Release();
        }
    }

    private static async Task DownloadAsync(
        string url,
        string targetPath,
        IProgress<InstallProgress>? progress,
        string version,
        CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Http.Timeout);
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        await InstallProgress.SaveAsync(response.Content, targetPath, progress, timeout.Token, version);
    }

    /// <summary>
    /// 解压压缩包里的程序文件到 payloadDir。
    /// 支持两种布局：
    ///   · 合并包（资源站）：绿色版文件夹（名字由 update.json 指定）+ Setup.exe + update.json
    ///   · 绿色版包（GitHub）：程序文件直接在根目录
    /// </summary>
    internal static bool ExtractPackage(
        string packagePath,
        string payloadDir,
        out string? manifestVersion,
        out string? setupInside)
    {
        manifestVersion = null;
        setupInside = null;

        using var archive = ZipFile.OpenRead(packagePath);

        // 注意：不同打包工具生成的 zip，内部路径分隔符可能是 "/" 也可能是 "\"
        //（PowerShell 5.1 的 Compress-Archive 就是反斜杠），这里统一成 "/" 再判断。
        static string Normalize(string fullName) => fullName.Replace('\\', '/');

        // 先读 update.json：里面有版本号，以及"绿色版文件夹叫什么"
        // （合并包里那个文件夹刻意用产品全名，方便用户直接拖拽）
        var portableFolder = "portable";

        var manifestEntry = archive.Entries.FirstOrDefault(e =>
            Normalize(e.FullName).Equals("update.json", StringComparison.OrdinalIgnoreCase));

        if (manifestEntry is not null)
        {
            try
            {
                using var stream = manifestEntry.Open();
                using var document = JsonDocument.Parse(stream);

                if (document.RootElement.TryGetProperty("version", out var versionElement))
                {
                    manifestVersion = versionElement.GetString();
                }

                if (document.RootElement.TryGetProperty("portable", out var portableElement) &&
                    !string.IsNullOrWhiteSpace(portableElement.GetString()))
                {
                    portableFolder = portableElement.GetString()!.Trim().TrimEnd('/');
                }
            }
            catch
            {
                // 元信息读不出来就按默认布局处理
            }
        }

        // 合并包里的安装器
        var setupEntry = archive.Entries.FirstOrDefault(e =>
            !Normalize(e.FullName).Contains('/') && AppUpdateService.IsSetupExecutable(e.Name));

        if (setupEntry is not null)
        {
            setupInside = Path.Combine(Path.GetDirectoryName(payloadDir)!, setupEntry.Name);
            setupEntry.ExtractToFile(setupInside, true);
        }

        // 合并包：只取「绿色版文件夹」下的文件；绿色版包：程序文件直接在根目录
        var portablePrefix = portableFolder + "/";

        var hasPortableFolder = archive.Entries.Any(e =>
            Normalize(e.FullName).StartsWith(portablePrefix, StringComparison.OrdinalIgnoreCase));

        // 合并包缺少绿色版目录时只允许提取安装器，不能把根目录当绿色版。
        if (!hasPortableFolder && (manifestEntry != null || setupEntry != null)) return false;
        var hasApp = false;

        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue; // 目录条目
            }

            var fullName = Normalize(entry.FullName);
            string relative;

            if (hasPortableFolder)
            {
                if (!fullName.StartsWith(portablePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                relative = fullName[portablePrefix.Length..];
            }
            else
            {
                // 绿色版包：程序文件直接在根目录
                relative = fullName;
            }

            if (string.IsNullOrEmpty(relative))
            {
                continue;
            }

            var destination = Path.GetFullPath(Path.Combine(payloadDir, relative.Replace('/', Path.DirectorySeparatorChar)));
            var payloadRoot = Path.GetFullPath(payloadDir) + Path.DirectorySeparatorChar;

            // 防 Zip Slip
            if (!destination.StartsWith(payloadRoot, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var parent = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            entry.ExtractToFile(destination, true);
            if (relative.Equals("Aurora.exe", StringComparison.OrdinalIgnoreCase) ||
                relative.Equals("AdofaiModManager.exe", StringComparison.OrdinalIgnoreCase)) hasApp = true;
        }

        return hasApp;
    }

    /// <summary>
    /// 打开安装包，交给用户自己走安装向导（**不做静默安装**）。
    /// 带 /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS：安装器会在需要时自动关闭本程序，
    /// 装完后再自动把它打开，用户不必手动重启。
    /// </summary>
    private static SelfUpdateResult LaunchInstaller(string installerPath, out Process? installer)
    {
        installer = null;
        try
        {
            installer = Process.Start(new ProcessStartInfo(installerPath)
            {
                UseShellExecute = true,
                Arguments = "/CLOSEAPPLICATIONS /RESTARTAPPLICATIONS",
            });

            if (installer == null) return new(false, "无法启动安装程序。");
            return new SelfUpdateResult(
                true,
                "安装程序已打开，请按提示完成更新（安装时会自动关闭 Aurora，装完自动重新打开）。",
                ShouldExit: false);
        }
        catch (Exception ex)
        {
            return new SelfUpdateResult(false, $"打开安装程序失败：{ex.Message}");
        }
    }

    private static SelfUpdateResult LaunchPortableUpdater(
        string payloadDir,
        string targetDir,
        string workRoot)
    {
        try
        {
            var target = targetDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var log = Path.Combine(AppPaths.LogDirectory, "update.log");

            // 当前正在运行的 exe：脚本要等它退出。
            // 更新包里的新 exe：更新完要启动它。两者可能不同名
            // （例如从旧名 AdofaiModManager.exe 换成 Aurora.exe），所以分开判断。
            var currentExe = Path.GetFileName(Environment.ProcessPath ?? "Aurora.exe");
            var newExe = File.Exists(Path.Combine(payloadDir, "Aurora.exe")) ? "Aurora.exe" : "AdofaiModManager.exe";
            if (!File.Exists(Path.Combine(payloadDir, newExe))) return new(false, "更新包中缺少 Aurora 主程序。");

            // 按进程号等待，而不是按 exe 名字：
            // 用户同时开着另一份 Aurora（例如别的目录里的绿色版）时，按名字会一直等下去，更新永远不执行
            var pid = Environment.ProcessId;
            var newExePath = Path.Combine(target, newExe);

            Directory.CreateDirectory(AppPaths.LogDirectory);

            var scriptPath = Path.Combine(Path.GetTempPath(), $"aurora-apply-{Guid.NewGuid():N}.cmd");

            // 路径直接嵌进批处理：% 会被 cmd 当成变量展开，要写成 %%
            static string Bat(string value) => value.Replace("%", "%%");

            // 注意：脚本只能写 ASCII。
            // .NET Core 默认不带 GBK(936) 等旧代码页，而且 cmd 对 UTF-8 中文也不友好，
            // 所以这里的提示/日志一律用英文，避免"编码不可用"这类意外。
            //
            // robocopy 退出码 ≥ 8 表示有文件没复制成功（例如被杀毒软件占用）。这时不能照常启动 ——
            // 程序目录里是新旧混杂的文件。改为保留解压出来的新版本，打开它和日志，让用户手动覆盖。
            // /R:3 /W:2：robocopy 默认对占用的文件重试 100 万次、每次等 30 秒，等于卡死。
            var script = $"""
                @echo off
                set "LOG={Bat(log)}"
                echo [%date% %time%] waiting for the app to exit... >> "%LOG%"

                :wait
                tasklist /fi "pid eq {pid}" /nh 2>nul | find "{pid}" >nul
                if not errorlevel 1 (
                    ping -n 2 127.0.0.1 >nul
                    goto wait
                )

                echo [%date% %time%] copying new version into "{Bat(target)}" >> "%LOG%"
                robocopy "{Bat(payloadDir)}" "{Bat(target)}" /E /IS /IT /R:3 /W:2 /NFL /NDL /NJH /NJS /NP >> "%LOG%" 2>&1
                set RC=%errorlevel%
                echo [%date% %time%] robocopy exit code %RC% >> "%LOG%"
                if %RC% GEQ 8 goto failed

                if /i not "{Bat(currentExe)}"=="{Bat(newExe)}" del "{Bat(target)}\{Bat(currentExe)}" 2>nul

                echo [%date% %time%] starting the app... >> "%LOG%"
                start "" "{Bat(newExePath)}"

                rmdir /s /q "{Bat(payloadDir)}" 2>nul
                rmdir /s /q "{Bat(workRoot)}" 2>nul
                del "%~f0" 2>nul
                exit /b 0

                :failed
                echo [%date% %time%] UPDATE FAILED: some files could not be replaced. >> "%LOG%"
                echo Please copy everything in the opened folder "{Bat(payloadDir)}" into "{Bat(target)}" manually, then start Aurora. >> "%LOG%"
                start "" notepad "%LOG%"
                start "" explorer "{Bat(payloadDir)}"
                del "%~f0" 2>nul
                exit /b 1
                """;

            // 关键：cmd.exe 是按"系统 OEM 代码页"读取批处理文件的。
            // 如果脚本里有中文路径（例如 D:\umm优化\...），就必须用同一个代码页写入，
            // 否则 cmd 读到的路径是乱码，robocopy 会复制到错误的位置。
            // 而 .NET Core 默认不带 936 等旧代码页，需要先注册提供程序。
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

            // 代码页表示不了的字符（例如中文系统上的日文路径）默认会被换成 "?"，脚本就会复制到错误的位置：
            // 改成遇到就报错，宁可不自动更新
            var encoding = Encoding.GetEncoding(
                CultureInfo.CurrentCulture.TextInfo.OEMCodePage,
                EncoderFallback.ExceptionFallback,
                DecoderFallback.ExceptionFallback);

            // 另外：cmd 对换行很挑，必须是 CRLF（C# 源文件里是 LF）。
            var normalized = script.Replace("\r\n", "\n").Replace("\n", "\r\n");

            try
            {
                File.WriteAllText(scriptPath, normalized, encoding);
            }
            catch (EncoderFallbackException)
            {
                TryDeleteFile(scriptPath);
                return new SelfUpdateResult(
                    false,
                    "程序所在目录或临时目录的路径里有当前系统编码无法表示的字符，无法自动替换文件。请到发布页手动下载更新。");
            }

            using var scriptProcess = Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{scriptPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            });

            if (scriptProcess == null) return new(false, "无法启动更新脚本。");
            return new SelfUpdateResult(true, "正在替换文件，Aurora 即将退出并自动重启完成更新。", ShouldExit: true);
        }
        catch (Exception ex)
        {
            return new SelfUpdateResult(false, $"准备替换失败：{ex.Message}");
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // 忽略
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }
        catch
        {
            // 删不掉就算了（下次启动系统会清临时目录）
        }
    }

    /// <summary>
    /// 本地测试包沿用原名。网络包以选中的发布附件名为准，缺失时才读取直链中的文件名。
    /// </summary>
    internal static string ResolveFileName(AppUpdateInfo info, string url, bool isInstaller)
    {
        if (info.IsLocalTestPackage)
        {
            var local = Path.GetFileName(url);
            if (!string.IsNullOrWhiteSpace(local))
            {
                return local;
            }
        }

        if (!string.IsNullOrWhiteSpace(info.FileName)) return info.FileName;
        try
        {
            var fromUrl = Path.GetFileName(new Uri(url).AbsolutePath);
            if (!string.IsNullOrWhiteSpace(fromUrl) && fromUrl.Contains('.'))
            {
                return fromUrl;
            }
        }
        catch
        {
            // 不是合法 URI 就忽略，继续用下面的兜底
        }

        return isInstaller ? "setup.exe" : "update.zip";
    }

    private enum ChecksumResult
    {
        /// <summary>哈希出现在 SHA256SUMS.txt 里</summary>
        Verified,

        /// <summary>拿到了校验文件，但哈希对不上</summary>
        Mismatch,

        /// <summary>拿不到校验文件（GitHub 连不上 / 旧版本没有发布校验文件）</summary>
        Unavailable,
    }

    /// <summary>计算文件的 SHA256（大写十六进制，和 ATL / SHA256SUMS 的写法一致）。</summary>
    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    /// <summary>
    /// 到 GitHub 本版本的 Release 里取 SHA256SUMS.txt，核对下载文件的哈希。
    ///
    /// 校验文件由 installer\build-installer.ps1 生成，包含绿色版 zip、安装包和资源站合并包三个文件，
    /// 所以不管从哪个通道下载，只要能连上 GitHub 就能核对。
    /// 连不上 GitHub 时（国内常见）退化为不校验，并在结果里注明 —— 资源站通道已经固定了条目 slug，
    /// 校验主要是防"资源站上的文件被替换"。
    /// </summary>
    private static async Task<ChecksumResult> VerifyChecksumAsync(string filePath, string version, CancellationToken ct)
    {
        string sums;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));

            var url = $"https://github.com/{AppUpdateService.GitHubOwner}/{AppUpdateService.GitHubRepo}"
                      + $"/releases/download/v{Uri.EscapeDataString(version)}/SHA256SUMS.txt";

            using var response = await Http.GetAsync(url, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                AppPaths.AppendDebugLog($"[selfupdate] 取校验文件失败：{(int)response.StatusCode}");
                return ChecksumResult.Unavailable;
            }

            sums = await response.Content.ReadAsStringAsync(timeout.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            AppPaths.AppendDebugLog($"[selfupdate] 取校验文件失败：{ex.Message}");
            return ChecksumResult.Unavailable;
        }

        // 每行：<64 位十六进制>  <文件名>（sha256sum 格式，文件名前可能带 *）
        var known = sums
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ', 2)[0])
            .Where(hash => hash.Length == 64 && hash.All(Uri.IsHexDigit))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (known.Count == 0)
        {
            AppPaths.AppendDebugLog("[selfupdate] 校验文件里没有可用的哈希");
            return ChecksumResult.Unavailable;
        }

        string actual;
        using (var stream = File.OpenRead(filePath))
        {
            actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
        }

        var ok = known.Contains(actual);
        AppPaths.AppendDebugLog($"[selfupdate] 校验 {Path.GetFileName(filePath)} sha256={actual} 结果={(ok ? "通过" : "不一致")}");
        return ok ? ChecksumResult.Verified : ChecksumResult.Mismatch;
    }

    private static SelfUpdateResult WithNote(SelfUpdateResult result, string note) =>
        result.Success && note.Length > 0 ? result with { Message = result.Message + note } : result;

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Aurora/{AppUpdateService.CurrentVersion}");
        return client;
    }
}
