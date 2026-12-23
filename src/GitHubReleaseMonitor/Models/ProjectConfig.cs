using System.Text.Json.Serialization;

namespace GitHubReleaseMonitor.Models;

/// <summary>
/// 一个被监控的 GitHub 仓库（项目管理配置 + 最近一次检查结果缓存）。
/// </summary>
public sealed class ProjectConfig
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>显示名称，如 "FilmCraft"。</summary>
    public string Name { get; set; } = "";

    public string Owner { get; set; } = "";

    public string Repo { get; set; } = "";

    /// <summary>用户当前使用的版本，如 "v0.21.1"。用于与最新 Release 比较判断是否有新版本。</summary>
    public string CurrentVersion { get; set; } = "";

    /// <summary>本地已安装软件的路径（由扫描导入或检查时自动识别，用于检查时同步当前版本）。</summary>
    public string? LocalSourcePath { get; set; }

    /// <summary>是否把 Pre-release 也纳入“最新版本”。</summary>
    public bool IncludePrerelease { get; set; }

    public DateTimeOffset? LastCheckedAt { get; set; }

    /// <summary>上一次请求返回的 ETag，用于 If-None-Match 条件请求节省 API 配额。</summary>
    public string? ETag { get; set; }

    /// <summary>最近一次成功获取到的 Release 快照。</summary>
    public ReleaseSnapshot? CachedRelease { get; set; }

    [JsonIgnore]
    public string RepoFullName => $"{Owner}/{Repo}";
}
