using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AdofaiModManager.Services;

/// <summary>
/// 接口响应的磁盘缓存。
///
/// 目的：减少对资源站的重复请求（图标、mod 列表、详情都不必每次启动重新拉）。
/// 策略：写入 JSON 文件，用文件的最后写入时间判断是否过期。
/// </summary>
public static class ApiCache
{
    private static readonly object WriteLock = new();
    private static int _generation;
    internal static int Generation => Volatile.Read(ref _generation);
    private static long _freshAfter;

    // 在线页手动刷新仍保留上次快照，断网时可继续显示。
    internal static void Expire()
    {
        lock (WriteLock)
        {
            Interlocked.Increment(ref _generation);
            Volatile.Write(ref _freshAfter, DateTime.UtcNow.Ticks);
        }
    }
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>取缓存（未过期才算命中）。</summary>
    public static bool TryGet<T>(string key, TimeSpan ttl, out T? value) =>
        TryGetCore(key, ttl, out value);

    /// <summary>取缓存（忽略过期时间，用于请求失败时回退）。</summary>
    public static bool TryGetStale<T>(string key, out T? value) =>
        TryGetCore(key, null, out value);

    public static void Set<T>(string key, T value) => Set(key, value, Generation);

    internal static void Set<T>(string key, T value, int generation)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.ApiCacheDirectory);
            var path = PathFor(key);
            var temp = path + $".{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(value));
                lock (WriteLock)
                {
                    if (generation == _generation) File.Move(temp, path, true);
                }
            }
            finally { File.Delete(temp); }
        }
        catch
        {
            // 缓存失败不影响功能
        }
    }

    /// <summary>
    /// 清空磁盘缓存（手动「检查全部更新」时用，保证这次真的联网，
    /// 而不是几秒内全部命中缓存、看起来像"没检查"）。
    /// </summary>
    public static void Clear()
    {
        lock (WriteLock)
        {
            Interlocked.Increment(ref _generation);
            DeleteFiles();
        }
    }

    private static void DeleteFiles()
    {
        try
        {
            if (!Directory.Exists(AppPaths.ApiCacheDirectory))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(AppPaths.ApiCacheDirectory))
            {
                try
                {
                    File.Delete(file);
                }
                catch
                {
                    // 个别文件删不掉就算了
                }
            }
        }
        catch
        {
            // 清缓存失败不影响功能
        }
    }

    /// <summary>按参数生成一个稳定的缓存键。</summary>
    public static string Key(string prefix, params string?[] parts) =>
        prefix + "-" + Hash(string.Join('|', parts));

    private static bool TryGetCore<T>(string key, TimeSpan? ttl, out T? value)
    {
        value = default;

        try
        {
            var path = PathFor(key);
            if (!File.Exists(path))
            {
                return false;
            }

            if (ttl is not null)
            {
                var modified = File.GetLastWriteTimeUtc(path);
                if (modified.Ticks < Volatile.Read(ref _freshAfter) || DateTime.UtcNow - modified > ttl) return false;
            }

            // 读取旧快照时允许后台原子替换路径；已打开的句柄仍然读取完整的旧文件。
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            value = JsonSerializer.Deserialize<T>(stream, Options);
            return value is not null;
        }
        catch
        {
            return false;
        }
    }

    private static string PathFor(string key) =>
        Path.Combine(AppPaths.ApiCacheDirectory, key + ".json");

    public static string Hash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes)[..32].ToLowerInvariant();
    }
}
