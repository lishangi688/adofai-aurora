using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using AdofaiModManager.Models;

namespace AdofaiModManager.Services;

/// <summary>
/// 内核（UMM loader）管理：内置内核、自建更新通道、下载、部署、回滚。
/// </summary>
public sealed class KernelService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private static readonly HttpClient Http = CreateHttpClient();

    private static readonly string[] SnapshotFiles =
    [
        "UnityModManager.dll",
        "0Harmony.dll",
        "dnlib.dll",
        "UnityModManager.xml",
        "Config.xml",
    ];

    private readonly LoaderService _loader;
    private readonly object _kernelLock = new();

    /// <summary>软件内置的稳定内核目录。</summary>
    public string BundledPath { get; } =
        Path.Combine(AppContext.BaseDirectory, "Resources", "UmmLoader");

    /// <summary>本地已下载 / 备份的内核存放目录。</summary>
    public string KernelsRoot { get; }

    public KernelService(LoaderService loader, string? kernelsRoot = null)
    {
        _loader = loader;
        KernelsRoot = kernelsRoot ?? Path.Combine(AppPaths.DataDirectory, "kernels");
    }

    public KernelInfo? GetBundled() => ReadKernel(BundledPath, "bundled");

    /// <summary>内置 + 本地已下载 / 备份的全部内核。</summary>
    public IReadOnlyList<KernelInfo> GetLocalKernels()
    {
        lock (_kernelLock) return GetLocalKernelsCore();
    }

    private IReadOnlyList<KernelInfo> GetLocalKernelsCore()
    {
        var list = new List<KernelInfo>();

        var bundled = GetBundled();
        if (bundled is not null)
        {
            list.Add(bundled);
        }

        try
        {
            RecoverKernelBackups();
            if (Directory.Exists(KernelsRoot))
            {
                foreach (var dir in Directory.GetDirectories(KernelsRoot))
                {
                    if (Path.GetFileName(dir).StartsWith(".aurora-", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!IsDeployableKernel(dir)) continue;
                    var kernel = ReadKernel(dir, "downloaded");
                    if (kernel is not null)
                    {
                        list.Add(kernel);
                    }
                }
            }
        }
        catch
        {
            // 忽略
        }

        // 按归一化版本去重（例如 0.32.5 与 0.32.5.0 视为同一版本），优先保留靠前的（内置优先）
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<KernelInfo>();
        foreach (var kernel in list)
        {
            if (seen.Add(NormalizeVersion(kernel.Version)))
            {
                result.Add(kernel);
            }
        }

        return result;
    }

    public KernelInfo? FindLocal(string version)
    {
        return GetLocalKernels().FirstOrDefault(k =>
            string.Equals(k.Version, version, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>已部署到游戏里的内核版本（读取 UnityModManager.dll 的程序集版本）。</summary>
    public string? GetDeployedVersion()
    {
        try
        {
            var dll = Path.Combine(_loader.LoaderPath, "UnityModManager.dll");
            if (!File.Exists(dll))
            {
                return null;
            }

            return System.Reflection.AssemblyName.GetAssemblyName(dll).Version?.ToString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>部署指定内核。</summary>
    public InstallResult Deploy(KernelInfo kernel)
    {
        using var criticalWork = CriticalWork.TryBegin("部署 UMM 内核");
        if (criticalWork is null) return new(false, CriticalWork.ExitMessage);

        var previous = GetDeployedVersion();
        SnapshotDeployed();
        var result = _loader.DeployFromDirectory(kernel.Directory);

        if (result.Success)
        {
            // 重新部署同一版本不改变"上一个版本"
            if (previous is not null && CompareVersions(previous, GetDeployedVersion()) != 0) RememberPrevious(previous);
            return new InstallResult(true, $"内核 {kernel.Version} 已部署。");
        }

        return result;
    }

    // 各游戏目录上一次成功切换前的版本。内核缓存由所有实例共用，所以要按目录记录。
    private string HistoryPath => Path.Combine(KernelsRoot, "previous.json");

    private string HistoryKey => SteamGameLocator.NormalizePath(_loader.GamePath);

    private Dictionary<string, string> ReadHistory()
    {
        try
        {
            if (File.Exists(HistoryPath) &&
                JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(HistoryPath)) is { } saved)
                return new(saved, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            AppPaths.AppendDebugLog($"[kernel] 无法读取回滚记录：{ex.Message}");
        }
        return new(StringComparer.OrdinalIgnoreCase);
    }

    private void RememberPrevious(string version)
    {
        lock (_kernelLock)
        {
            try
            {
                var history = ReadHistory();
                history[HistoryKey] = version;
                AppPaths.WriteAllTextAtomic(HistoryPath, JsonSerializer.Serialize(history, WriteOptions));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppPaths.AppendDebugLog($"[kernel] 无法保存回滚记录：{ex.Message}");
            }
        }
    }

    /// <summary>
    /// 回滚的目标：优先恢复上一次切换前的版本（降级后就是更高的那个版本）；
    /// 没有记录或备份已不在时，选比当前低的最高版本。
    /// </summary>
    internal KernelInfo? GetRollbackTarget()
    {
        var current = GetDeployedVersion();
        var kernels = GetLocalKernels();
        if (ReadHistory().GetValueOrDefault(HistoryKey) is { } previous &&
            (current is null || CompareVersions(previous, current) != 0) &&
            kernels.FirstOrDefault(k => CompareVersions(k.Version, previous) == 0) is { } last)
            return last;

        return kernels
            .Where(k => current is null || CompareVersions(k.Version, current) < 0)
            .OrderByDescending(k => k.Version, Comparer<string>.Create(CompareVersions))
            .FirstOrDefault();
    }

    /// <summary>回滚到上一次部署的内核版本。</summary>
    public InstallResult Rollback()
    {
        if (GetRollbackTarget() is not { } chosen)
        {
            return new InstallResult(false, "没有可以回滚的内核版本。");
        }

        var result = Deploy(chosen);
        return result.Success ? new InstallResult(true, $"已回滚到内核 {chosen.Version}。") : result;
    }

    /// <summary>部署前把当前已有内核备份到本地，便于回滚。</summary>
    public void SnapshotDeployed()
    {
        lock (_kernelLock)
        {
            var created = false;
            string? targetDir = null;
            try
            {
                var version = GetDeployedVersion();
                var loaderStatus = _loader.Detect();
                if (string.IsNullOrWhiteSpace(version) || !Directory.Exists(_loader.LoaderPath) ||
                    !loaderStatus.WinhttpExists || !File.Exists(_loader.WinhttpPath))
                {
                    return; // 代理不属于 UMM 时不创建残缺回滚包
                }

                targetDir = Path.Combine(KernelsRoot, Sanitize(version));
                if (Directory.Exists(targetDir))
                {
                    if (IsDeployableKernel(targetDir)) return;
                    RemoveTemporaryDirectory(targetDir);
                }

                Directory.CreateDirectory(targetDir);
                created = true;

                foreach (var name in SnapshotFiles)
                {
                    var source = Path.Combine(_loader.LoaderPath, name);
                    if (File.Exists(source))
                    {
                        File.Copy(source, Path.Combine(targetDir, name), true);
                    }
                }

                // 部署时按游戏位数挑 winhttp_x64 / winhttp_x86，备份也得按位数命名，
                // 否则 32 位游戏回滚到这份备份会报"内核缺少注入组件"
                var winhttpName = loaderStatus.Is64BitGame ? "winhttp_x64.dll" : "winhttp_x86.dll";
                File.Copy(_loader.WinhttpPath, Path.Combine(targetDir, winhttpName), true);

                File.WriteAllText(
                    Path.Combine(targetDir, "kernel.json"),
                    JsonSerializer.Serialize(new { version, name = "UnityModManager", note = "部署前自动备份" }, WriteOptions));
                if (!IsDeployableKernel(targetDir))
                {
                    RemoveTemporaryDirectory(targetDir);
                }
            }
            catch
            {
                if (created && targetDir is not null) RemoveTemporaryDirectory(targetDir);
            }
        }
    }

    // 备注：自建「内核更新通道（manifest）」已移除 —— 内核更新改为
    // ① 从资源站「工具库」获取最新 UMM；② 用户导入本地 zip。

    /// <summary>
    /// 下载（并校验、解压）一个内核版本到本地。
    /// allowLocalFile：只有用户自己选的本地 zip 才为 true；资源站等远端给的地址一律只接受 http(s)，
    /// 否则一个 \\host\share\x.zip 这样的值会让 File.Exists 去连 SMB 共享。
    /// </summary>
    public Task<(KernelInfo? Kernel, string Message)> DownloadAsync(
        KernelRelease release,
        CancellationToken ct = default,
        bool allowLocalFile = false) =>
        PrepareKernelAsync(release, ct, allowLocalFile, useAssemblyVersion: false);

    private async Task<(KernelInfo? Kernel, string Message)> PrepareKernelAsync(
        KernelRelease release, CancellationToken ct, bool allowLocalFile, bool useAssemblyVersion)
    {
        if (string.IsNullOrWhiteSpace(release.Version))
        {
            return (null, "清单里的版本号为空。");
        }

        if (string.IsNullOrWhiteSpace(release.DownloadUrl))
        {
            return (null, "该版本没有提供下载地址。");
        }

        // 本地导入也可能需要复制、校验和解压大文件，统一在后台准备内核。
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        string? tempZip = null;
        string? staging = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(KernelsRoot);
            var version = release.Version;
            var targetDir = Path.Combine(KernelsRoot, Sanitize(version));

            tempZip = Path.Combine(Path.GetTempPath(), $"amm-kernel-{Guid.NewGuid():N}.zip");

            var isHttp = Uri.TryCreate(release.DownloadUrl, UriKind.Absolute, out var uri)
                         && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

            if (isHttp)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(Http.Timeout);
                using var response = await Http.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                response.EnsureSuccessStatusCode();
                await using var file = File.Create(tempZip);
                await response.Content.CopyToAsync(file, timeout.Token);
            }
            else if (allowLocalFile && File.Exists(release.DownloadUrl))
            {
                File.Copy(release.DownloadUrl, tempZip, true);
            }
            else
            {
                return (null, "内核地址无效（不是网络地址，也不是本地文件）。");
            }

            if (!string.IsNullOrWhiteSpace(release.Sha256))
            {
                var actual = ComputeSha256(tempZip);
                if (!actual.Equals(release.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return (null, "校验失败：下载的内核与清单里的 sha256 不一致，已放弃（可能被篡改或下载不完整）。");
                }
            }

            // 解压、程序集校验和元数据写入都在同一文件系统的临时目录完成。
            // 不提前清空旧版，也不把站点版本号当作导入过程中的中转目录。
            staging = Path.Combine(KernelsRoot, $".aurora-new-{Guid.NewGuid():N}");
            Directory.CreateDirectory(staging);
            ExtractKernel(tempZip, staging, ct);
            NormalizeDirectory(staging);
            var dll = Path.Combine(staging, "UnityModManager.dll");
            if (!File.Exists(dll))
            {
                return (null, "该内核包里没有找到 UnityModManager.dll，可能不是有效的内核包。");
            }

            var assembly = System.Reflection.AssemblyName.GetAssemblyName(dll);
            if (assembly.Name != "UnityModManager")
            {
                return (null, "该内核包里的 UnityModManager.dll 不是有效的 UnityModManager 程序集，已放弃。");
            }

            if (LoaderService.ValidateKernelDirectory(staging, _loader.Detect().Is64BitGame) is { } missingComponent)
            {
                return (null, $"该内核包无法部署：{missingComponent}");
            }

            if (useAssemblyVersion && assembly.Version != null)
            {
                version = assembly.Version.ToString();
                targetDir = Path.Combine(KernelsRoot, Sanitize(version));
            }

            await File.WriteAllTextAsync(
                Path.Combine(staging, "kernel.json"),
                JsonSerializer.Serialize(new
                {
                    version,
                    name = "UnityModManager",
                    upstream = release.Upstream,
                    note = release.Notes,
                }, WriteOptions),
                ct);

            ct.ThrowIfCancellationRequested();
            CommitKernel(staging, targetDir);
            staging = null;
            return (new KernelInfo
            {
                Version = version,
                Directory = targetDir,
                Source = "downloaded",
                Notes = release.Notes,
            }, $"内核 {version} 已下载。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (null, "已取消导入内核。");
        }
        catch (OperationCanceledException)
        {
            return (null, "下载内核超时，请稍后重试。");
        }
        catch (Exception ex)
        {
            return (null, $"下载内核失败：{ex.Message}");
        }
        finally
        {
            if (staging != null) RemoveTemporaryDirectory(staging);
            try
            {
                if (tempZip != null) File.Delete(tempZip);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppPaths.AppendDebugLog($"[kernel] 无法清理临时包：{ex.Message}");
            }
        }
    }

    private static void ExtractKernel(string zipPath, string staging, CancellationToken ct)
    {
        // 某些 Windows 压缩工具使用反斜杠。Linux 会把它当作文件名的一部分，
        // 因此先统一分隔符，再检查每个文件的目标是否位于暂存目录内。
        var root = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var name = entry.FullName.Replace('\\', '/');
            if (name.EndsWith('/')) continue;
            if (Path.IsPathRooted(name) || name.Split('/').Contains(".."))
                throw new InvalidDataException("内核包包含无效路径。");
            var path = Path.GetFullPath(Path.Combine(root, name));
            if (!path.StartsWith(root, StringComparison.Ordinal))
                throw new InvalidDataException("内核文件超出暂存目录。");

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            entry.ExtractToFile(path);
        }
    }

    private void CommitKernel(string staging, string target)
    {
        lock (_kernelLock)
        {
            if (new DirectoryInfo(target).LinkTarget != null)
                throw new IOException($"内核目录是符号链接，请先检查：{target}");

            if (!Directory.Exists(target))
            {
                Directory.Move(staging, target);
                return;
            }

            // 改名失败时恢复原目录。即使还原失败，也要保留备份，不能在 finally 中清掉它。
            var backup = Path.Combine(KernelsRoot, $".aurora-old-{Guid.NewGuid():N}");
            Directory.Move(target, backup);
            try
            {
                Directory.Move(staging, target);
            }
            catch
            {
                Directory.Move(backup, target);
                throw;
            }
            RemoveTemporaryDirectory(backup);
        }
    }

    private void RecoverKernelBackups()
    {
        if (!Directory.Exists(KernelsRoot)) return;
        foreach (var dir in Directory.GetDirectories(KernelsRoot, ".aurora-old-*"))
        {
            try
            {
                if (new DirectoryInfo(dir).LinkTarget is not null) continue;
                if (!IsDeployableKernel(dir)) continue;
                var kernel = ReadKernel(dir, "downloaded");
                if (kernel is null) continue;
                var target = Path.Combine(KernelsRoot, Sanitize(kernel.Version));
                if (Directory.Exists(target))
                {
                    var targetKernel = ReadKernel(target, "downloaded");
                    if (IsDeployableKernel(target) && targetKernel is not null &&
                        string.Equals(NormalizeVersion(targetKernel.Version), NormalizeVersion(kernel.Version), StringComparison.Ordinal))
                    {
                        RemoveTemporaryDirectory(dir);
                        continue;
                    }

                    // 正式目录不完整或元数据损坏，先把坏目录隔离，再恢复唯一可部署的完整备份。
                    var aside = Path.Combine(KernelsRoot, $".aurora-recovered-{Guid.NewGuid():N}");
                    Directory.Move(target, aside);
                    try
                    {
                        Directory.Move(dir, target);
                    }
                    catch
                    {
                        Directory.Move(aside, target);
                        throw;
                    }
                    AppPaths.AppendDebugLog($"[kernel] 已隔离不完整缓存并恢复备份：{kernel.Version}");
                    continue;
                }

                Directory.Move(dir, target);
                AppPaths.AppendDebugLog($"[kernel] 已恢复上次提交中断留下的内核缓存：{kernel.Version}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                AppPaths.AppendDebugLog($"[kernel] 无法恢复缓存备份 {Path.GetFileName(dir)}：{ex.Message}");
            }
        }
    }

    private bool IsDeployableKernel(string directory)
    {
        if (!Directory.Exists(directory)) return false;
        var is64 = _loader.Detect().Is64BitGame;
        if (LoaderService.ValidateKernelDirectory(directory, is64) is not null) return false;
        try
        {
            var assembly = System.Reflection.AssemblyName.GetAssemblyName(Path.Combine(directory, "UnityModManager.dll"));
            return assembly.Name == "UnityModManager";
        }
        catch
        {
            return false;
        }
    }

    private static void RemoveTemporaryDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppPaths.AppendDebugLog($"[kernel] 无法清理临时目录：{ex.Message}");
        }
    }

    /// <summary>
    /// 从本地 zip 或 URL 导入内核包（例如从 Nexus Mods 下载的 UnityModManager）。
    /// allowLocalFile 只在 source 是用户自己选的本地文件时传 true。
    /// </summary>
    public async Task<(KernelInfo? Kernel, string Message)> ImportAsync(
        string source,
        string? version = null,
        CancellationToken ct = default,
        bool allowLocalFile = false,
        string? sha256 = null)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return (null, "没有指定内核来源。");
        }

        var release = new KernelRelease
        {
            Version = string.IsNullOrWhiteSpace(version) ? "imported" : version.Trim(),
            DownloadUrl = source.Trim(),
            Sha256 = sha256,
            Notes = "本地导入 / 手动指定",
        };

        var (kernel, message) = await PrepareKernelAsync(release, ct, allowLocalFile, useAssemblyVersion: true);
        return kernel == null ? (null, message) : (kernel, $"内核 {kernel.Version} 已就绪。");
    }

    public static int CompareVersions(string? a, string? b)
    {
        var left = ParseVersion(a);
        var right = ParseVersion(b);

        for (var i = 0; i < 4; i++)
        {
            var compare = left[i].CompareTo(right[i]);
            if (compare != 0)
            {
                return compare;
            }
        }

        return 0;
    }

    private static string NormalizeVersion(string? value) => string.Join('.', ParseVersion(value));

    /// <summary>
    /// 界面显示用：四段版本号且末段为 0 时去掉末段（0.33.3.0 → 0.33.3），
    /// 避免和 kernel.json 里的 0.33.4 看起来不是一套编号。
    /// </summary>
    public static string ToDisplayVersion(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return string.Empty;
        }

        var parts = text.Split('.');
        return parts.Length == 4 && parts[3] == "0"
            ? string.Join('.', parts, 0, 3)
            : text;
    }

    private static int[] ParseVersion(string? value)    {
        var result = new int[4];
        if (string.IsNullOrWhiteSpace(value))
        {
            return result;
        }

        var parts = value.Split('.', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length && i < 4; i++)
        {
            var digits = new string(parts[i].SkipWhile(c => !char.IsDigit(c)).TakeWhile(char.IsDigit).ToArray());
            int.TryParse(digits, out result[i]);
        }

        return result;
    }

    private static KernelInfo? ReadKernel(string directory, string source)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return null;
            }

            var jsonPath = Path.Combine(directory, "kernel.json");
            string? version = null;
            string? notes = null;

            if (File.Exists(jsonPath))
            {
                using var stream = File.OpenRead(jsonPath);
                using var doc = JsonDocument.Parse(stream);
                if (doc.RootElement.TryGetProperty("version", out var v))
                {
                    version = v.GetString();
                }

                if (doc.RootElement.TryGetProperty("note", out var n))
                {
                    notes = n.GetString();
                }
            }

            if (string.IsNullOrWhiteSpace(version))
            {
                var dll = Path.Combine(directory, "UnityModManager.dll");
                if (File.Exists(dll))
                {
                    version = System.Reflection.AssemblyName.GetAssemblyName(dll).Version?.ToString();
                }
            }

            if (string.IsNullOrWhiteSpace(version))
            {
                return null;
            }

            return new KernelInfo { Version = version, Directory = directory, Source = source, Notes = notes };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>若内核包多套了一层目录，则把内容提上来。</summary>
    private static void NormalizeDirectory(string directory)
    {
        if (File.Exists(Path.Combine(directory, "UnityModManager.dll")))
        {
            return;
        }

        var found = Directory.GetFiles(directory, "UnityModManager.dll", SearchOption.AllDirectories);
        if (found.Length != 1)
        {
            return;
        }

        var parent = Path.GetDirectoryName(found[0]);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
        {
            return;
        }

        foreach (var entry in Directory.GetFileSystemEntries(parent))
        {
            var name = Path.GetFileName(entry);
            var destination = Path.Combine(directory, name);
            if (File.Exists(entry))
            {
                File.Copy(entry, destination, true);
                File.Delete(entry);
            }
            else if (Directory.Exists(entry))
            {
                if (Directory.Exists(destination))
                {
                    Directory.Delete(destination, true);
                }

                Directory.Move(entry, destination);
            }
        }

        if (parent != directory && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
        {
            Directory.Delete(parent, true);
        }
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string Sanitize(string version)
    {
        // 内核版本来自资源站或 ZIP，不能让“.”、“..”把目标目录指向内核根目录或其父目录。
        if (version.Trim() is "." or ".." || version.StartsWith(".aurora-", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("内核版本不能是相对目录或保留目录。");
        }

        var invalid = Path.GetInvalidFileNameChars();
        return new string(version.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AdofaiModManager/0.1");
        return client;
    }
}
