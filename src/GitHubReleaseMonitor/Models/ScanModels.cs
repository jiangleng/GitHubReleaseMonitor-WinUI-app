using CommunityToolkit.Mvvm.ComponentModel;

namespace GitHubReleaseMonitor.Models;

/// <summary>候选仓库的匹配置信度。</summary>
public enum ScanConfidence
{
    /// <summary>来自直接证据（Git remote、app-update.yml、package.json、注册表 URL 等）。</summary>
    High,

    /// <summary>GitHub 搜索名称完全匹配，或 README/目录名匹配。</summary>
    Medium,

    /// <summary>GitHub 搜索名称部分匹配，需用户核对。</summary>
    Low,
}

/// <summary>本地软件扫描选项。</summary>
public sealed class ScanOptions
{
    public bool ScanInstalledPrograms { get; set; } = true;

    public bool ScanCommonProgramDirs { get; set; } = true;

    public bool ScanCustomDirectories { get; set; }

    public List<string> CustomDirectories { get; set; } = new();

    /// <summary>自定义目录递归深度（1 = 仅当前目录，2 = 再下一层，依此类推）。</summary>
    public int MaxDepth { get; set; } = 2;

    /// <summary>对未能直接识别的软件调用 GitHub 仓库搜索进行匹配。</summary>
    public bool UseGitHubSearch { get; set; } = true;

    /// <summary>导入的项目是否包含预发布版本 (Pre-release)。默认 false，仅监控正式版本。</summary>
    public bool IncludePrerelease { get; set; }
}

/// <summary>一次本地扫描的完整结果。</summary>
public sealed class ScanResult
{
    public List<ScanCandidate> Candidates { get; } = new();

    public List<string> Warnings { get; } = new();
}

/// <summary>扫描到的一个候选项目：本地软件 + 识别出的 GitHub 仓库 + 本地版本。</summary>
public sealed partial class ScanCandidate : ObservableObject
{
    public string Name { get; set; } = "";

    public string Owner { get; set; } = "";

    public string Repo { get; set; } = "";

    public string LocalVersion { get; set; } = "";

    /// <summary>识别依据，如 "Electron app-update.yml"、"本地 Git 仓库 origin"。</summary>
    public string Evidence { get; set; } = "";

    /// <summary>本地软件所在路径，便于用户核对。</summary>
    public string SourcePath { get; set; } = "";

    public ScanConfidence Confidence { get; set; } = ScanConfidence.Low;

    /// <summary>是否已在监控列表中（已存在的项目不能再导入）。</summary>
    [ObservableProperty] private bool _alreadyMonitored;

    /// <summary>是否勾选导入（仅对未在监控列表中的项目有效）。</summary>
    [ObservableProperty] private bool _isSelected;

    public string RepoFullName => $"{Owner}/{Repo}";

    public string VersionDisplay => string.IsNullOrWhiteSpace(LocalVersion) ? "本地版本：未知" : $"本地版本：{LocalVersion}";

    public string ConfidenceText => Confidence switch
    {
        ScanConfidence.High => "置信度：高",
        ScanConfidence.Medium => "置信度：中",
        _ => "置信度：低",
    };

    public string RepoLine => $"{RepoFullName}    {VersionDisplay}    {ConfidenceText}";

    public string SourceLine => string.Join(" · ", new[] { Evidence, SourcePath }.Where(s => !string.IsNullOrWhiteSpace(s)));

    public bool IsSelectable => !AlreadyMonitored;

    public string NameWithState => AlreadyMonitored ? $"{Name}（已在监控列表）" : Name;

    partial void OnAlreadyMonitoredChanged(bool value)
    {
        OnPropertyChanged(nameof(IsSelectable));
        OnPropertyChanged(nameof(NameWithState));
    }
}
