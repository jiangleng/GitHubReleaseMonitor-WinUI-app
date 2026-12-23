using System.Globalization;
using System.Text.Json.Serialization;

namespace GitHubReleaseMonitor.Models;

/// <summary>
/// Release 中的一个下载附件（与 GitHub API 字段对应，同时用于本地缓存持久化）。
/// </summary>
public sealed class ReleaseAsset
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("download_count")]
    public int DownloadCount { get; set; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }

    [JsonPropertyName("browser_download_url")]
    public string BrowserDownloadUrl { get; set; } = "";

    [JsonIgnore]
    public string SizeDisplay => $"大小: {FormatSize(Size)}";

    [JsonIgnore]
    public string DownloadCountDisplay => $"下载次数: {DownloadCount.ToString("N0", CultureInfo.InvariantCulture)}";

    [JsonIgnore]
    public string UpdatedAtDisplay => $"更新时间: {UpdatedAt.ToLocalTime():yyyy-MM-dd HH:mm}";

    /// <summary>详情卡片中一行展示：大小 / 下载次数 / 更新时间。</summary>
    [JsonIgnore]
    public string MetaLine => $"{SizeDisplay}    {DownloadCountDisplay}    {UpdatedAtDisplay}";

    public static string FormatSize(long bytes)
    {
        const double kb = 1024.0;
        const double mb = kb * 1024.0;
        const double gb = mb * 1024.0;

        if (bytes < kb) return $"{bytes} B";
        if (bytes < mb) return $"{(bytes / kb).ToString("0.##", CultureInfo.InvariantCulture)} KB";
        if (bytes < gb) return $"{(bytes / mb).ToString("0.00", CultureInfo.InvariantCulture)} MB";
        return $"{(bytes / gb).ToString("0.00", CultureInfo.InvariantCulture)} GB";
    }
}

/// <summary>
/// 一次 Release 的最新快照（由 GitHub API 返回并缓存到本地，便于离线展示）。
/// </summary>
public sealed class ReleaseSnapshot
{
    public string TagName { get; set; } = "";
    public string Name { get; set; } = "";
    public string HtmlUrl { get; set; } = "";
    public string Body { get; set; } = "";
    public string AuthorLogin { get; set; } = "";
    public DateTimeOffset PublishedAt { get; set; }
    public bool IsPrerelease { get; set; }
    public List<ReleaseAsset> Assets { get; set; } = new();

    /// <summary>总下载次数（各附件之和），用于列表/状态栏扩展统计。</summary>
    [JsonIgnore]
    public long TotalDownloads => Assets.Sum(a => (long)a.DownloadCount);
}
