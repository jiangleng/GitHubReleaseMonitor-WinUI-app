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

    public AppSettings Clone() => new()
    {
        CheckOnStartup = CheckOnStartup,
        AutoCheckIntervalMinutes = AutoCheckIntervalMinutes,
        GitHubToken = GitHubToken,
        AiEnabled = AiEnabled,
        AiBaseUrl = AiBaseUrl,
        AiApiKey = AiApiKey,
        AiModel = AiModel,
        AiTargetLanguage = AiTargetLanguage,
    };
}
