using System.Globalization;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;

namespace GitHubReleaseMonitor.Models;

/// <summary>
/// Release 中的一个下载附件（与 GitHub API 字段对应，同时用于本地缓存持久化）。
/// 下载状态属于运行期 UI 状态，不会被序列化。
/// </summary>
public sealed class ReleaseAsset : ObservableObject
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

    /// <summary>GitHub API 提供的附件摘要（如 "sha256:..."），旧缓存中可能为空。</summary>
    [JsonPropertyName("digest")]
    public string Digest { get; set; } = "";

    // ── 运行期下载状态（不序列化） ─────────────────────────────────

    private bool _isQueued;
    private bool _isDownloading;
    private double _downloadProgress;
    private bool _progressKnown;
    private string _downloadedPath = "";

    /// <summary>是否正在排队等待下载槽位。</summary>
    [JsonIgnore] public bool IsQueued => _isQueued;

    /// <summary>是否正在下载该附件。</summary>
    [JsonIgnore] public bool IsDownloading => _isDownloading;

    /// <summary>下载进度（0~100）；未知时为 0（配合 IsIndeterminate）。</summary>
    [JsonIgnore] public double DownloadProgress => _downloadProgress;

    /// <summary>本次下载完成后的本地完整路径；未下载时为空。</summary>
    [JsonIgnore] public string DownloadedPath => _downloadedPath;

    [JsonIgnore] public bool HasDownloaded => _downloadedPath.Length > 0;

    [JsonIgnore] public bool CanDownload => !_isDownloading && !_isQueued && !string.IsNullOrWhiteSpace(BrowserDownloadUrl);

    [JsonIgnore] public bool IsIndeterminate => (_isDownloading && !_progressKnown) || _isQueued;

    /// <summary>进度条/取消按钮可见性：排队中或下载中都显示。</summary>
    [JsonIgnore] public Visibility IsDownloadingVisibility => _isQueued || _isDownloading ? Visibility.Visible : Visibility.Collapsed;

    [JsonIgnore] public Visibility DownloadedVisibility => HasDownloaded ? Visibility.Visible : Visibility.Collapsed;

    [JsonIgnore] public Visibility DownloadStateVisibility =>
        _isQueued || _isDownloading || HasDownloaded ? Visibility.Visible : Visibility.Collapsed;

    [JsonIgnore] public string DownloadButtonText => _isQueued
        ? "排队等待"
        : _isDownloading
            ? (_progressKnown ? $"下载中 {_downloadProgress:0}%" : "下载中…")
            : HasDownloaded ? "重新下载" : "下载";

    [JsonIgnore] public string DownloadStateText => _isQueued
        ? "排队等待下载…"
        : _isDownloading
            ? (_progressKnown ? $"正在下载… {_downloadProgress:0}%" : "正在下载…")
            : HasDownloaded ? $"已下载：{_downloadedPath}" : "";

    /// <summary>附件是否为可运行的安装包/安装程序（.exe/.msi/.msix 等）。</summary>
    [JsonIgnore]
    public bool IsInstallerFile => IsInstallerName(Name);

    public static bool IsInstallerName(string? name)
    {
        var value = (name ?? "").Trim();
        if (value.Length == 0) return false;
        return value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith(".msix", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith(".msixbundle", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith(".appx", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith(".appxbundle", StringComparison.OrdinalIgnoreCase);
    }

    [JsonIgnore]
    public bool CanOpenInstaller => HasDownloaded && IsInstallerFile;

    [JsonIgnore]
    public Visibility OpenInstallerVisibility => CanOpenInstaller ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>加入下载队列（尚未占用下载槽位），清空旧下载状态。</summary>
    public void MarkQueued()
    {
        _isQueued = true;
        _isDownloading = false;
        _downloadProgress = 0;
        _progressKnown = false;
        _downloadedPath = "";
        RaiseDownloadState();
    }

    /// <summary>占用下载槽位后开始真正的 HTTP 下载。</summary>
    public void BeginDownload()
    {
        _isQueued = false;
        _isDownloading = true;
        _downloadProgress = 0;
        _progressKnown = false;
        _downloadedPath = "";
        RaiseDownloadState();
    }

    /// <summary>更新下载进度。percent 为 null 表示总大小未知，显示不确定进度条。</summary>
    public void ReportDownloadProgress(double? percent)
    {
        if (!_isDownloading) return;

        _progressKnown = percent is not null;
        _downloadProgress = percent is { } p ? Math.Clamp(p, 0, 100) : 0;
        OnPropertyChanged(nameof(DownloadProgress));
        OnPropertyChanged(nameof(IsIndeterminate));
        OnPropertyChanged(nameof(DownloadButtonText));
        OnPropertyChanged(nameof(DownloadStateText));
    }

    /// <summary>下载完成。</summary>
    public void CompleteDownload(string path)
    {
        _isQueued = false;
        _isDownloading = false;
        _downloadProgress = 100;
        _progressKnown = true;
        _downloadedPath = path;
        RaiseDownloadState();
    }

    /// <summary>下载被取消或失败。</summary>
    public void CancelDownload()
    {
        _isQueued = false;
        _isDownloading = false;
        _downloadProgress = 0;
        _progressKnown = false;
        RaiseDownloadState();
    }

    private void RaiseDownloadState()
    {
        OnPropertyChanged(nameof(IsQueued));
        OnPropertyChanged(nameof(IsDownloading));
        OnPropertyChanged(nameof(DownloadProgress));
        OnPropertyChanged(nameof(IsIndeterminate));
        OnPropertyChanged(nameof(IsDownloadingVisibility));
        OnPropertyChanged(nameof(HasDownloaded));
        OnPropertyChanged(nameof(DownloadedVisibility));
        OnPropertyChanged(nameof(DownloadStateVisibility));
        OnPropertyChanged(nameof(DownloadedPath));
        OnPropertyChanged(nameof(DownloadButtonText));
        OnPropertyChanged(nameof(DownloadStateText));
        OnPropertyChanged(nameof(CanDownload));
        OnPropertyChanged(nameof(IsInstallerFile));
        OnPropertyChanged(nameof(CanOpenInstaller));
        OnPropertyChanged(nameof(OpenInstallerVisibility));
    }

    // ── 展示辅助 ─────────────────────────────────────────────────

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
