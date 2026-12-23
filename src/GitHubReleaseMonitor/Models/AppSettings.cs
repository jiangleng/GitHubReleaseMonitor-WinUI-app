namespace GitHubReleaseMonitor.Models;

/// <summary>
/// 应用设置（保存在 %LocalAppData%\GitHubReleaseMonitor\settings.json）。
/// </summary>
public sealed class AppSettings
{
    /// <summary>启动后自动检查全部项目。</summary>
    public bool CheckOnStartup { get; set; } = true;

    /// <summary>后台定时检查间隔（分钟），0 表示关闭。</summary>
    public int AutoCheckIntervalMinutes { get; set; } = 30;

    /// <summary>可选 GitHub Token（只读公开仓库只需 public_repo 即可；不填则为匿名 60 次/小时）。</summary>
    public string GitHubToken { get; set; } = "";

    public AppSettings Clone() => new()
    {
        CheckOnStartup = CheckOnStartup,
        AutoCheckIntervalMinutes = AutoCheckIntervalMinutes,
        GitHubToken = GitHubToken,
    };
}
