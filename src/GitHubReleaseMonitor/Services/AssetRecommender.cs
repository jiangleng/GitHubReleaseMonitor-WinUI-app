using GitHubReleaseMonitor.Models;

namespace GitHubReleaseMonitor.Services;

/// <summary>
/// 根据当前运行平台（Windows x64）从 Release 附件中挑选最适合直接下载安装的包，
/// 适合用来一键下载推荐附件，而不是让用户在上传的几十个文件中自己找。
/// </summary>
public static class AssetRecommender
{
    public static ReleaseAsset? PickRecommended(IReadOnlyList<ReleaseAsset>? assets)
    {
        if (assets is null || assets.Count == 0) return null;

        ReleaseAsset? best = null;
        var bestScore = int.MinValue;
        foreach (var asset in assets)
        {
            if (string.IsNullOrWhiteSpace(asset.Name) || string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl))
                continue;
            var score = Score(asset.Name);
            if (score > bestScore)
            {
                bestScore = score;
                best = asset;
            }
        }

        // 只推荐相对可信的 Windows 安装包/压缩包，避免误推 Linux / macOS / 源码包
        return bestScore > 0 ? best : null;
    }

    private static int Score(string name)
    {
        var lower = name.ToLowerInvariant();
        if (lower.Contains("source code") || lower.Contains("sourcecode") ||
            lower.EndsWith(".sha256") || lower.EndsWith(".sha512") || lower.EndsWith(".sig") ||
            lower.EndsWith(".blockmap") || lower.EndsWith(".asc") || lower.EndsWith(".dsym") ||
            lower.EndsWith(".pdb") || lower.EndsWith(".json") || lower.EndsWith(".txt") ||
            lower.EndsWith(".yml") || lower.EndsWith(".yaml"))
            return int.MinValue;

        var isMac = EndsWithAny(lower, ".dmg", ".pkg") || lower.Contains("darwin") || lower.Contains("macos") || lower.Contains("osx");
        var isLinux = EndsWithAny(lower, ".deb", ".rpm", ".appimage", ".snap") || lower.Contains("linux");
        var isAndroid = lower.EndsWith(".apk") || lower.Contains("android");
        if (isMac || isLinux || isAndroid) return int.MinValue;

        var score = 0;
        var hasWindows = lower.Contains("win") || lower.Contains("windows") || lower.Contains("msvc");
        if (hasWindows) score += 50;
        if (lower.Contains("win64") || lower.Contains("x64") || lower.Contains("amd64") || lower.Contains("x86_64"))
            score += 25;
        if (lower.Contains("arm64") || lower.Contains("aarch64")) score -= 45;
        if (lower.Contains("win32") || lower.Contains("x86") || lower.Contains("i386") || lower.Contains("ia32"))
            score -= 35;

        if (lower.EndsWith(".msi")) score += 35;
        else if (lower.EndsWith(".msixbundle")) score += 32;
        else if (lower.EndsWith(".msix")) score += 30;
        else if (lower.EndsWith(".exe")) score += 28;
        else if (lower.EndsWith(".zip")) score += 18;
        else if (lower.EndsWith(".7z")) score += 14;
        else if (EndsWithAny(lower, ".gz", ".xz", ".bz2", ".tar")) score -= 10;
        else score -= 15;

        // 安装包优先于压缩包：一键下载后可直接打开/运行安装程序
        if (EndsWithAny(lower, ".exe", ".msi", ".msix", ".msixbundle", ".appx", ".appxbundle")) score += 60;

        if (lower.Contains("setup") || lower.Contains("installer") || lower.Contains("install")) score += 8;
        if (lower.Contains("portable")) score += 4;
        if (lower.Contains("symbols") || lower.Contains("debug")) score -= 80;
        if (lower.Contains("source") || lower.Contains("sdk")) score -= 50;

        // 仅当明确带上 Windows 标记，或本身就是通用桌面安装包扩展名时，才允许推荐
        if (!hasWindows && !EndsWithAny(lower, ".msi", ".msixbundle", ".msix", ".exe", ".zip", ".7z"))
            return int.MinValue;

        return score;
    }

    private static bool EndsWithAny(string text, params string[] suffixes) =>
        suffixes.Any(s => text.EndsWith(s, StringComparison.OrdinalIgnoreCase));
}
