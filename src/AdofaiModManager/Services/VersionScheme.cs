using System.Text.RegularExpressions;
using AdofaiModManager.Services.Sources;

namespace AdofaiModManager.Services;

internal enum VersionRelation { Unknown, Same, RemoteOlder, RemoteNewer }

/// <summary>Mod 更新判断。推荐标记决定下载目标，独立的版本历史决定本地是否落后。</summary>
public static class VersionScheme
{
    internal static string Identity(string? version)
    {
        var text = version?.Trim() ?? string.Empty;
        return text.Length > 1 && text[0] is 'v' or 'V' && char.IsAsciiDigit(text[1]) ? text[1..] : text;
    }

    internal static bool Identical(string? left, string? right) => !string.IsNullOrWhiteSpace(left) &&
        string.Equals(Identity(left), Identity(right), StringComparison.OrdinalIgnoreCase);

    internal static bool SameLocalVersion(string? left, string? right) =>
        Identical(left, right) || string.IsNullOrWhiteSpace(left) && string.IsNullOrWhiteSpace(right);

    // 优先使用站内原始标识。仅在没有精确匹配且规范化后唯一时，接受 v 前缀等差异。
    internal static T? FindUnique<T>(IEnumerable<T> versions, string? target, Func<T, string?> label) where T : class
    {
        if (string.IsNullOrWhiteSpace(target)) return null;
        T? exact = null, equivalent = null;
        var ambiguous = false;
        foreach (var version in versions)
        {
            var id = label(version);
            if (!Identical(id, target)) continue;
            if (string.Equals(id, target, StringComparison.OrdinalIgnoreCase))
            {
                if (exact != null) return null;
                exact = version;
            }
            if (equivalent != null) ambiguous = true;
            equivalent = version;
        }
        return exact ?? (ambiguous ? null : equivalent);
    }

    internal static bool NeedsHistory(string? local, string? remote) =>
        !string.IsNullOrWhiteSpace(local) && !string.IsNullOrWhiteSpace(remote) && !Identical(local, remote);

    internal static string Badge(string? local, string? remote, IReadOnlyList<VersionStamp>? history, bool hasInstallFile = true) =>
        Evaluate(local, remote, history) switch
        {
            VersionRelation.RemoteNewer => hasInstallFile ? "可更新" : "暂无安装包",
            VersionRelation.Unknown when NeedsHistory(local, remote) => "版本不同",
            _ => "已安装",
        };

    internal static VersionRelation Evaluate(string? local, string? remote, IReadOnlyList<VersionStamp>? history = null)
    {
        if (Identical(local, remote)) return VersionRelation.Same;
        if (string.IsNullOrWhiteSpace(local) || string.IsNullOrWhiteSpace(remote)) return VersionRelation.Unknown;
        return FromHistory(local, remote, history) ?? CompareLabels(Identity(local), Identity(remote));
    }

    // 只在同一来源内比较时间。保留 API 的新到旧顺序，不能用下拉框按版本号重排后的列表。
    internal static VersionRelation? FromHistory(string? local, string? remote, IReadOnlyList<VersionStamp>? history)
    {
        if (history is not { Count: > 1 }) return null;
        int from = -1, to = -1;
        for (var i = 0; i < history.Count; i++)
        {
            if (Identical(local, history[i].Version))
            {
                if (from >= 0) return VersionRelation.Unknown;
                from = i;
            }
            if (Identical(remote, history[i].Version))
            {
                if (to >= 0) return VersionRelation.Unknown;
                to = i;
            }
        }
        if (from < 0 || to < 0) return null;
        if (from == to) return VersionRelation.Same;
        if (history[from].Date is { } a && history[to].Date is { } b)
            return a == b ? VersionRelation.Unknown : b > a ? VersionRelation.RemoteNewer : VersionRelation.RemoteOlder;
        return to < from ? VersionRelation.RemoteNewer : VersionRelation.RemoteOlder;
    }

    // 无历史时只比较有明确对应关系的数字段。不能按单词字典序推断发布阶段，
    // 也不能把未知的本地开发版当成旧版。保留完整分隔符和括号，避免 1.10 / 11.0 等碰撞。
    private static VersionRelation CompareLabels(string local, string remote)
    {
        const string pattern = @"^([0-9]+(?:\.[0-9]+)*)(.*)$";
        var a = Regex.Match(local, pattern);
        var b = Regex.Match(remote, pattern);
        if (!a.Success || !b.Success) return VersionRelation.Unknown;
        var left = a.Groups[1].Value.Split('.');
        var right = b.Groups[1].Value.Split('.');
        var suffix = a.Groups[2].Value;
        var targetSuffix = b.Groups[2].Value;
        var plain = suffix.Length == 0 && targetSuffix.Length == 0;
        if (!plain && left.Length != right.Length) return VersionRelation.Unknown;
        // 手装开发版的标记可能含分支名、日期或构建号，不能仅凭前面的数字触发覆盖。
        const string revision = @"^([-_. ]*[a-zA-Z]*)([0-9]+)([a-zA-Z]?)$";
        var x = Regex.Match(suffix, revision);
        var y = Regex.Match(targetSuffix, revision);
        if (suffix.Length > 0 && (!x.Success || !y.Success ||
            !string.Equals(x.Groups[1].Value, y.Groups[1].Value, StringComparison.OrdinalIgnoreCase)))
            return VersionRelation.Unknown;
        if (targetSuffix.Length > 0 && !y.Success) return VersionRelation.Unknown;
        for (var i = 0; i < Math.Max(left.Length, right.Length); i++)
        {
            var order = NumberOrder(left.ElementAtOrDefault(i) ?? "0", right.ElementAtOrDefault(i) ?? "0");
            if (order != 0) return Relation(order);
        }
        if (plain) return VersionRelation.Same;

        // 同一种修订格式可比较序号，例如 -171、_beta2、w40c；阶段名称不同留给来源历史。
        if (!x.Success || !y.Success) return VersionRelation.Unknown;
        var number = NumberOrder(x.Groups[2].Value, y.Groups[2].Value);
        if (number != 0) return Relation(number);
        var letter = StringComparer.OrdinalIgnoreCase.Compare(x.Groups[3].Value, y.Groups[3].Value);
        return letter == 0 ? VersionRelation.Unknown : Relation(letter);
    }

    private static int NumberOrder(string a, string b)
    {
        a = a.TrimStart('0');
        b = b.TrimStart('0');
        return a.Length == b.Length ? string.CompareOrdinal(a, b) : a.Length.CompareTo(b.Length);
    }

    private static VersionRelation Relation(int order) => order < 0 ? VersionRelation.RemoteNewer : VersionRelation.RemoteOlder;

    public static bool IsRemoteNewer(string? local, string? remote) => Evaluate(local, remote) == VersionRelation.RemoteNewer;
}
