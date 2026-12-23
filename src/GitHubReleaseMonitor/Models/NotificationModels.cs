using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;

namespace GitHubReleaseMonitor.Models;

/// <summary>通知类型常量（用于过滤、显示图标与去重）。</summary>
public static class NotificationKinds
{
    public const string UpdateAvailable = "UpdateAvailable";
    public const string DownloadCompleted = "DownloadCompleted";
    public const string DownloadFailed = "DownloadFailed";
    public const string CheckFailed = "CheckFailed";
    public const string Info = "Info";
}

/// <summary>
/// 一条本机通知记录，会持久化到 notifications.json 供通知中心查看。
/// 只保存数据字段，显示辅助属性全部 [JsonIgnore]。
/// </summary>
public sealed class AppNotification : ObservableObject
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Kind { get; set; } = NotificationKinds.Info;

    public string Title { get; set; } = "";

    public string Message { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    private bool _isRead;

    public bool IsRead
    {
        get => _isRead;
        set
        {
            if (SetProperty(ref _isRead, value))
                OnPropertyChanged(nameof(UnreadVisibility));
        }
    }

    /// <summary>关联的项目 Id；为 null 时表示全局通知（例如批量检查失败）。</summary>
    public Guid? ProjectId { get; set; }

    /// <summary>用于阻止同一事件反复写入通知历史（例如同一仓库的同一 Tag）。</summary>
    public string DedupKey { get; set; } = "";

    [JsonIgnore]
    public Visibility UnreadVisibility => _isRead ? Visibility.Collapsed : Visibility.Visible;

    [JsonIgnore]
    public string KindDisplay => Kind switch
    {
        NotificationKinds.UpdateAvailable => "发现新版本",
        NotificationKinds.DownloadCompleted => "下载完成",
        NotificationKinds.DownloadFailed => "下载失败",
        NotificationKinds.CheckFailed => "检查失败",
        _ => "提示",
    };

    [JsonIgnore]
    public string KindGlyph => Kind switch
    {
        NotificationKinds.UpdateAvailable => "\uE895",
        NotificationKinds.DownloadCompleted => "\uE896",
        NotificationKinds.DownloadFailed => "\uE783",
        NotificationKinds.CheckFailed => "\uE7BA",
        _ => "\uE946",
    };

    [JsonIgnore]
    public string CreatedAtDisplay
    {
        get
        {
            var local = CreatedAt.ToLocalTime();
            return local.Date == DateTime.Today
                ? $"今天 {local:HH:mm}"
                : $"{local:yyyy-MM-dd HH:mm}";
        }
    }
}
