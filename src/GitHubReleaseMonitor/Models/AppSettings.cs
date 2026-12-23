namespace GitHubReleaseMonitor.Models;

/// <summary>
/// 应用设置（保存在 %LocalAppData%\GitHubReleaseMonitor\settings.json）。
/// </summary>
public sealed class AppSettings
{
    /// <summary>当前设置结构版本（v5：下载队列/安装包自动打开与通知分类；v4：AI 术语表；v3：GitHub API 地址、开机启动、AI 并发与自定义提示词）。</summary>
    public const int CurrentSettingsVersion = 5;

    /// <summary>设置结构版本，用于迁移旧默认值。</summary>
    public int SettingsVersion { get; set; }

    // ── 关闭主窗口（X）行为 ──

    /// <summary>每次点击关闭按钮都询问（默认，首次关闭时询问后保存用户选择）。</summary>
    public const string CloseWindowAsk = "Ask";

    /// <summary>点击关闭按钮时最小化到系统托盘。</summary>
    public const string CloseWindowMinimizeToTray = "MinimizeToTray";

    /// <summary>点击关闭按钮时退出程序。</summary>
    public const string CloseWindowExit = "Exit";

    /// <summary>关闭主窗口时的行为：Ask（每次询问）/ MinimizeToTray / Exit。</summary>
    public string CloseWindowAction { get; set; } = CloseWindowAsk;

    /// <summary>规范化关闭行为设置值，兼容空值与手动编辑的错误值。</summary>
    public static string NormalizeCloseWindowAction(string? value)
    {
        var v = (value ?? "").Trim();
        if (string.Equals(v, CloseWindowMinimizeToTray, StringComparison.OrdinalIgnoreCase))
            return CloseWindowMinimizeToTray;
        if (string.Equals(v, CloseWindowExit, StringComparison.OrdinalIgnoreCase))
            return CloseWindowExit;
        return CloseWindowAsk;
    }

    /// <summary>启动后自动检查全部项目。</summary>
    public bool CheckOnStartup { get; set; } = true;

    /// <summary>检查前同步本机已安装软件的版本（默认开启）。关闭后仍可手动“重新扫描本地版本”。</summary>
    public bool SyncLocalVersionsOnCheck { get; set; } = true;

    /// <summary>后台定时检查间隔（分钟），0 表示关闭；默认 60 分钟（每小时）。</summary>
    public int AutoCheckIntervalMinutes { get; set; } = 60;

    /// <summary>可选 GitHub Token（只读公开仓库只需 public_repo 即可；不填则为匿名 60 次/小时）。</summary>
    public string GitHubToken { get; set; } = "";

    /// <summary>GitHub API 地址，默认 https://api.github.com；可改为反向代理/镜像地址。</summary>
    public string GitHubApiBaseUrl { get; set; } = "https://api.github.com";

    /// <summary>登录 Windows 后自动启动本程序（写入 HKCU Run）。</summary>
    public bool StartWithWindows { get; set; }

    /// <summary>启动后直接最小化到系统托盘（仍会按设置执行启动检查与提醒）。</summary>
    public bool StartMinimizedToTray { get; set; }

    /// <summary>
    /// 用户已确认的更新提醒：key 为仓库全名（小写 owner/repo），value 为已确认的 Release Tag。
    /// 同一仓库的同一 Tag 确认后不再弹出右下角提醒；发布新 Tag 时仍会提醒。
    /// </summary>
    public Dictionary<string, string> AcknowledgedUpdates { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // ── AI 模型（用于翻译更新说明，OpenAI 兼容 Chat Completions 接口） ──

    /// <summary>是否启用 AI 翻译。</summary>
    public bool AiEnabled { get; set; }

    /// <summary>OpenAI 兼容接口的 Base URL，例如 https://api.deepseek.com/v1。</summary>
    public string AiBaseUrl { get; set; } = "https://api.openai.com/v1";

    /// <summary>API Key（本地模型如 Ollama 可留空）。以明文保存在本机 settings.json。</summary>
    public string AiApiKey { get; set; } = "";

    /// <summary>模型名称，例如 deepseek-chat、qwen-plus、gpt-4o-mini。</summary>
    public string AiModel { get; set; } = "";

    /// <summary>翻译目标语言。</summary>
    public string AiTargetLanguage { get; set; } = "简体中文";

    /// <summary>并行翻译分段的并发数（1–6，默认 3）。</summary>
    public int AiMaxConcurrency { get; set; } = 3;

    /// <summary>附加给 AI 的自定义翻译要求（可留空），例如“保留命令与配置键不译”。</summary>
    public string AiCustomPrompt { get; set; } = "";

    /// <summary>AI 术语表（每行“原文=译文”或自由文本），要求模型翻译时严格保持。</summary>
    public string AiGlossary { get; set; } = "";

    // ── 下载与安装包处理 ──────────────────────────────────────────

    /// <summary>检查发现新版本后，自动下载推荐附件（Windows 安装包优先）。</summary>
    public bool AutoDownloadRecommendedAssets { get; set; }

    /// <summary>安装包（.exe/.msi/.msix）下载完成后自动运行。</summary>
    public bool AutoOpenInstallerAfterDownload { get; set; }

    /// <summary>同时进行的最大下载数（1–5，默认 2）；其余下载会在队列中等待。</summary>
    public int MaxConcurrentDownloads { get; set; } = 2;

    // ── 通知中心 ────────────────────────────────────────────────

    /// <summary>是否使用系统托盘气泡提醒发现新版本（关闭后仍会写入通知中心）。</summary>
    public bool EnableTrayBalloonAlerts { get; set; } = true;

    /// <summary>发现新版本时写入通知中心（同一仓库同一 Tag 只记录一次）。</summary>
    public bool NotifyOnNewVersion { get; set; } = true;

    /// <summary>附件下载完成时写入通知中心。</summary>
    public bool NotifyOnDownloadCompleted { get; set; } = true;

    /// <summary>附件下载失败时写入通知中心。</summary>
    public bool NotifyOnDownloadFailed { get; set; } = true;

    /// <summary>项目检查失败时写入通知中心（同一批错误每天最多记录一次）。</summary>
    public bool NotifyOnCheckFailed { get; set; }

    private static string NormalizeRepoKey(string repo) => (repo ?? "").Trim().ToLowerInvariant();

    /// <summary>该项目的最新 Release Tag 是否已被用户确认过提醒。</summary>
    public bool IsUpdateAcknowledged(string repoFullName, string tag)
    {
        var key = NormalizeRepoKey(repoFullName);
        var normalizedTag = (tag ?? "").Trim();
        if (key.Length == 0 || normalizedTag.Length == 0 || AcknowledgedUpdates is null) return false;
        return AcknowledgedUpdates.TryGetValue(key, out var acked) &&
               string.Equals(acked?.Trim(), normalizedTag, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>记录用户已确认某个仓库的某个版本提醒。</summary>
    public void AcknowledgeUpdate(string repoFullName, string tag)
    {
        var key = NormalizeRepoKey(repoFullName);
        var normalizedTag = (tag ?? "").Trim();
        if (key.Length == 0 || normalizedTag.Length == 0) return;
        AcknowledgedUpdates ??= new(StringComparer.OrdinalIgnoreCase);
        AcknowledgedUpdates[key] = normalizedTag;
    }

    public AppSettings Clone() => new()
    {
        SettingsVersion = SettingsVersion,
        CloseWindowAction = NormalizeCloseWindowAction(CloseWindowAction),
        CheckOnStartup = CheckOnStartup,
        SyncLocalVersionsOnCheck = SyncLocalVersionsOnCheck,
        AutoCheckIntervalMinutes = AutoCheckIntervalMinutes,
        GitHubToken = GitHubToken,
        GitHubApiBaseUrl = GitHubApiBaseUrl,
        StartWithWindows = StartWithWindows,
        StartMinimizedToTray = StartMinimizedToTray,
        AcknowledgedUpdates = AcknowledgedUpdates is null
            ? new(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(AcknowledgedUpdates, StringComparer.OrdinalIgnoreCase),
        AiEnabled = AiEnabled,
        AiBaseUrl = AiBaseUrl,
        AiApiKey = AiApiKey,
        AiModel = AiModel,
        AiTargetLanguage = AiTargetLanguage,
        AiMaxConcurrency = AiMaxConcurrency,
        AiCustomPrompt = AiCustomPrompt,
        AiGlossary = AiGlossary,
        AutoDownloadRecommendedAssets = AutoDownloadRecommendedAssets,
        AutoOpenInstallerAfterDownload = AutoOpenInstallerAfterDownload,
        MaxConcurrentDownloads = MaxConcurrentDownloads,
        EnableTrayBalloonAlerts = EnableTrayBalloonAlerts,
        NotifyOnNewVersion = NotifyOnNewVersion,
        NotifyOnDownloadCompleted = NotifyOnDownloadCompleted,
        NotifyOnDownloadFailed = NotifyOnDownloadFailed,
        NotifyOnCheckFailed = NotifyOnCheckFailed,
    };
}
