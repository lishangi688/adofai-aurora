using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using AdofaiModManager.Models;

namespace AdofaiModManager.Services;

/// <summary>
/// 安全地加载网络图片（图标、头像）。
///
/// 缓存策略：内存 → 磁盘（7 天）→ 网络。
/// 这样**每次启动不会再从资源站重复拉一遍图标**，减轻站长压力；
/// 7 天后会重新获取，兼顾"图标可能更新"。
/// 失败时回退到过期缓存，最后才返回 null（绝不抛出，避免打崩 UI）。
/// </summary>
public static class ImageLoader
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromDays(7);

    private static readonly HttpClient Http = CreateHttpClient();

    private readonly record struct Key(string Url, int Edge);
    private static readonly ConcurrentDictionary<Key, Lazy<Task<PixelImage?>>> Pending = new();
    private static readonly SemaphoreSlim Slots = new(4);
    private static readonly Dictionary<Key, (PixelImage Image, long Cost, DateTime Expires)> Memory = [];
    private static long _bytes;
    private const long Budget = 32 * 1024 * 1024;

    private static readonly ConcurrentDictionary<string, DateTime> Failures = new();

    private static readonly TimeSpan FailureRetryDelay = TimeSpan.FromMinutes(3);

    public static Task<PixelImage?> LoadAsync(string? url, CancellationToken ct = default) => LoadAsync(url, 192, ct);

    internal static Task<PixelImage?> LoadArticleAsync(string? url) => LoadAsync(url, 1520, default);

    private static async Task<PixelImage?> LoadAsync(string? url, int edge, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        if (ct.IsCancellationRequested) return null;
        var key = new Key(url, edge);
        lock (Memory)
        {
            if (Memory.TryGetValue(key, out var cached) && cached.Expires > DateTime.UtcNow) return cached.Image;
        }

        // 最近失败过的地址先歇一会儿（坏链接不必每次刷新列表都重新等 30 秒超时）
        if (Failures.TryGetValue(url, out var failedAt) && DateTime.UtcNow - failedAt < FailureRetryDelay)
        {
            return null;
        }

        var work = Pending.GetOrAdd(key, k => new Lazy<Task<PixelImage?>>(() => LoadSharedAsync(k, uri)));
        // 取消只影响当前等待者，其他页面仍可复用同一请求。
        try { return await work.Value.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return null; }
    }

    private static async Task<PixelImage?> LoadSharedAsync(Key key, Uri uri)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        await Slots.WaitAsync().ConfigureAwait(false);
        try { return await ReadAsync(key, uri); }
        catch (Exception ex) { AppPaths.AppendDebugLog($"图标读取失败：{ex.Message}"); return null; }
        finally
        {
            Pending.TryRemove(key, out _);
            Slots.Release();
        }
    }

    private static PixelImage Remember(Key key, PixelImage image, DateTime expires)
    {
        var cost = (long)image.PixelWidth * image.PixelHeight * 4;
        lock (Memory)
        {
            if (Memory.Remove(key, out var previous)) _bytes -= previous.Cost;
            while (Memory.Count > 0 && (_bytes + cost > Budget || Memory.Count >= 512))
            {
                var oldest = Memory.MinBy(pair => pair.Value.Expires);
                _bytes -= oldest.Value.Cost;
                Memory.Remove(oldest.Key);
            }
            if (cost <= Budget)
            {
                Memory[key] = (image, cost, expires);
                _bytes += cost;
            }
        }
        return image;
    }

    private static async Task<PixelImage?> ReadAsync(Key key, Uri uri)
    {
        var url = key.Url;
        var ct = CancellationToken.None;
        var file = Path.Combine(AppPaths.IconCacheDirectory, ApiCache.Hash(url) + ".img");

        // 1) 磁盘缓存（未过期）
        var expires = File.GetLastWriteTimeUtc(file) + CacheTtl;
        if (expires > DateTime.UtcNow)
        {
            var bytes = await TryReadAsync(file, ct);
            if (bytes is not null)
            {
                var fromDisk = await DecodeAsync(bytes, key.Edge);
                if (fromDisk is not null)
                {
                    return Remember(key, fromDisk, expires);
                }
            }
        }

        // 2) 下载
        try
        {
            var data = await Http.GetByteArrayAsync(uri, ct);
            var image = await DecodeAsync(data, key.Edge);
            if (image is not null)
            {
                await TryWriteAsync(file, data, ct);
                return Remember(key, image, DateTime.UtcNow + CacheTtl);
            }
        }
        catch
        {
            // 走下面的过期缓存回退
        }

        // 3) 下载失败 → 用过期缓存顶一下
        if (File.Exists(file))
        {
            var bytes = await TryReadAsync(file, ct);
            if (bytes is not null && await DecodeAsync(bytes, key.Edge) is { } stale)
            {
                return Remember(key, stale, DateTime.UtcNow + FailureRetryDelay);
            }
        }

        // 失败只记"什么时候失败的"，过几分钟还会重试：
        // 原来直接把 null 写进内存缓存，网络临时抖一下，图标就一直空着直到重启
        if (Failures.Count > 2000)
        {
            // 长期挂着大量 mod 时别让这张表无限涨
            Failures.Clear();
        }

        Failures[url] = DateTime.UtcNow;
        return null;
    }

    private static async Task<byte[]?> TryReadAsync(string path, CancellationToken ct)
    {
        try
        {
            return await File.ReadAllBytesAsync(path, ct);
        }
        catch
        {
            return null;
        }
    }

    private static async Task TryWriteAsync(string path, byte[] data, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.IconCacheDirectory);
            var temp = path + $".{Guid.NewGuid():N}.tmp";
            try
            {
                await File.WriteAllBytesAsync(temp, data, ct);
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
        }
        catch
        {
            // 缓存失败不影响显示
        }
    }

    internal static async Task<PixelImage?> DecodeAsync(byte[] bytes, int edge)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            return await ImageCodec.DecodeAsync(stream, edge).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppPaths.AppendDebugLog($"图标解码失败：{ex.Message}");
            return null;
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AdofaiModManager/0.1");
        return client;
    }
}
