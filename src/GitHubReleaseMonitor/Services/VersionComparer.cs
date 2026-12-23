using System.Globalization;

namespace GitHubReleaseMonitor.Services;

/// <summary>
/// 语义化版本（SemVer）比较：支持 "v" 前缀、缺省段（v1.2 == v1.2.0）、
/// 第四段修订号（1.2.3.4 > 1.2.3，1.2.3.0 == 1.2.3）、
/// 预发布标识（1.0.0-beta.2 &lt; 1.0.0）以及构建元数据（+build 被忽略）。
/// </summary>
public static class VersionComparer
{
    /// <summary>latest 是否比 current 新。</summary>
    public static bool IsNewer(string? latest, string? current) => Compare(latest, current) > 0;

    /// <summary>版本号是否可解析为 SemVer 形式（如 v1.2.3 / 1.2.3-beta.1）。</summary>
    public static bool IsValid(string? value) => Parse(value) is not null;

    /// <summary>返回值 &gt; 0 表示 a 比 b 新；0 相同；&lt; 0 更旧。空值/无法解析视为最小。</summary>
    public static int Compare(string? a, string? b)
    {
        var pa = Parse(a);
        var pb = Parse(b);

        if (pa is null && pb is null)
            return string.Compare(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

        if (pa is null) return -1;
        if (pb is null) return 1;

        var core = pa.Value.Major.CompareTo(pb.Value.Major);
        if (core != 0) return core;
        core = pa.Value.Minor.CompareTo(pb.Value.Minor);
        if (core != 0) return core;
        core = pa.Value.Patch.CompareTo(pb.Value.Patch);
        if (core != 0) return core;
        core = pa.Value.Revision.CompareTo(pb.Value.Revision);
        if (core != 0) return core;

        return ComparePrerelease(pa.Value.Pre, pb.Value.Pre);
    }

    private static int ComparePrerelease(string[] a, string[] b)
    {
        // 没有预发布标识的正式版 > 任何预发布版本
        var aRelease = a.Length == 0;
        var bRelease = b.Length == 0;
        if (aRelease && bRelease) return 0;
        if (aRelease) return 1;
        if (bRelease) return -1;

        var len = Math.Min(a.Length, b.Length);
        for (var i = 0; i < len; i++)
        {
            var x = a[i];
            var y = b[i];
            if (x == y) continue;

            var xNum = long.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out var xn);
            var yNum = long.TryParse(y, NumberStyles.None, CultureInfo.InvariantCulture, out var yn);

            if (xNum && yNum) return xn.CompareTo(yn);
            if (xNum) return -1;   // 数字标识 < 字母标识
            if (yNum) return 1;
            return string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
        }

        return a.Length.CompareTo(b.Length);
    }

    private static (int Major, int Minor, int Patch, int Revision, string[] Pre)? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        var text = value.Trim();
        if (text.StartsWith('v') || text.StartsWith('V')) text = text[1..];

        // 去掉构建元数据 +build
        var plus = text.IndexOf('+');
        if (plus >= 0) text = text[..plus];

        // 独立出预发布标识 -prerelease
        string[] pre = Array.Empty<string>();
        var dash = text.IndexOf('-');
        if (dash >= 0)
        {
            var preText = text[(dash + 1)..];
            text = text[..dash];
            if (preText.Length > 0)
                pre = preText.Split('.', StringSplitOptions.RemoveEmptyEntries);
        }

        var parts = text.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;

        var nums = new int[4];
        for (var i = 0; i < 4 && i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out nums[i]))
                return null;
        }

        return (nums[0], nums[1], nums[2], nums[3], pre);
    }
}
