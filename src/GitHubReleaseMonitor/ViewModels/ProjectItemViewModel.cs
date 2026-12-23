using CommunityToolkit.Mvvm.ComponentModel;
using GitHubReleaseMonitor.Models;
using GitHubReleaseMonitor.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace GitHubReleaseMonitor.ViewModels;

public enum UpdateStatus
{
    Unknown,
    UpToDate,
    UpdateAvailable,
    Ignored,
    AheadOfLatest,
    Error,
}

/// <summary>
/// 左侧列表中的一个项目，同时是右侧详情面板的数据源。
/// 所有派生属性（标题、徽章文字/颜色、资源列表等）都在此计算，XAML 只做绑定。
/// </summary>
public sealed partial class ProjectItemViewModel : ObservableObject
{
    private static readonly List<ReleaseAsset> EmptyAssets = new();

    private static readonly SolidColorBrush RedBrush = new(Color.FromArgb(255, 0xD1, 0x34, 0x38));
    private static readonly SolidColorBrush GreenBrush = new(Color.FromArgb(255, 0x10, 0x7C, 0x10));
    private static readonly SolidColorBrush BlueBrush = new(Color.FromArgb(255, 0x00, 0x78, 0xD4));
    private static readonly SolidColorBrush GrayBrush = new(Color.FromArgb(255, 0x8A, 0x88, 0x86));

    public ProjectConfig Config { get; private set; }

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _repoFullName = "";
    [ObservableProperty] private string _currentVersion = "";
    [ObservableProperty] private bool _includePrerelease;
    [ObservableProperty] private ReleaseSnapshot? _latestRelease;
    [ObservableProperty] private DateTimeOffset? _lastCheckedAt;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private bool _isChecking;
    [ObservableProperty] private UpdateStatus _status = UpdateStatus.Unknown;

    // ── 本机版本检测结果（持久化到 Config） ───────────────────────
    [ObservableProperty] private string _localDetectedVersion = "";
    [ObservableProperty] private string _localVersionEvidence = "";
    [ObservableProperty] private string _localSourcePath = "";
    [ObservableProperty] private DateTimeOffset? _localVersionCheckedAt;
    [ObservableProperty] private string? _localVersionNotice;

    // ── AI 翻译（运行期状态，不持久化） ─────────────────────────
    [ObservableProperty] private string? _translatedBody;
    [ObservableProperty] private bool _isTranslating;
    [ObservableProperty] private string? _translationError;
    [ObservableProperty] private bool _showTranslation;
    // 流式翻译过程中的实时预览与进度（不持久化）
    [ObservableProperty] private string? _partialTranslation;
    [ObservableProperty] private int _translationChunksDone;
    [ObservableProperty] private int _translationChunksTotal;
    [ObservableProperty] private int _translationReceivedChars;

    public ProjectItemViewModel(ProjectConfig config)
    {
        Config = config;
        _name = config.Name;
        _repoFullName = config.RepoFullName;
        _currentVersion = config.CurrentVersion;
        _includePrerelease = config.IncludePrerelease;
        _latestRelease = config.CachedRelease;
        _lastCheckedAt = config.LastCheckedAt;
        _localDetectedVersion = config.LocalDetectedVersion ?? "";
        _localVersionEvidence = config.LocalVersionEvidence ?? "";
        _localSourcePath = config.LocalSourcePath ?? "";
        _localVersionCheckedAt = config.LocalVersionCheckedAt;
        RecalculateStatus();
    }

    // ── 供 XAML 绑定的派生属性 ───────────────────────────────────────

    public bool HasRelease => LatestRelease is not null;

    /// <summary>最新 Release 是否为预发布版本 (Pre-release)。</summary>
    public bool IsPrerelease => LatestRelease?.IsPrerelease == true;

    public Visibility IsPrereleaseVisibility => IsPrerelease ? Visibility.Visible : Visibility.Collapsed;

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    // XAML 直接绑定 Visibility，避免 Window 根 x:Bind 使用 Converter 的已知限制
    public Visibility IsCheckingVisibility => IsChecking ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>列表中的忙碌指示：正在检查更新或正在 AI 翻译。</summary>
    public bool IsBusy => IsChecking || IsTranslating;

    public Visibility IsBusyVisibility => IsBusy ? Visibility.Visible : Visibility.Collapsed;

    public Visibility HasErrorVisibility => HasError ? Visibility.Visible : Visibility.Collapsed;

    public Visibility HasNoAssetsVisibility => HasNoAssets ? Visibility.Visible : Visibility.Collapsed;

    public bool HasAssets => LatestRelease is { Assets.Count: > 0 };

    /// <summary>没有可展示的附件（尚未获取 Release，或该 Release 没有任何附件）。</summary>
    public bool HasNoAssets => !HasAssets;

    /// <summary>最新 Release 是否被用户标记为忽略。</summary>
    public bool IsIgnoredVersion =>
        LatestRelease is { TagName: var ignoreTag } &&
        !string.IsNullOrWhiteSpace(ignoreTag) &&
        !string.IsNullOrWhiteSpace(Config.IgnoredVersion) &&
        string.Equals(ignoreTag.Trim(), Config.IgnoredVersion.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>当前有可用更新时，才显示「更新当前版本到最新」按钮。</summary>
    public bool CanUpdateToLatest =>
        Status == UpdateStatus.UpdateAvailable && !string.IsNullOrWhiteSpace(LatestRelease?.TagName);

    /// <summary>最新 Release 存在时，可切换“忽略此版本 / 恢复提醒”。</summary>
    public bool CanToggleIgnore =>
        LatestRelease is { TagName: var tag } && !string.IsNullOrWhiteSpace(tag) &&
        (Status == UpdateStatus.UpdateAvailable || Status == UpdateStatus.Ignored);

    public Visibility CanToggleIgnoreVisibility => CanToggleIgnore ? Visibility.Visible : Visibility.Collapsed;

    public string ToggleIgnoreButtonText => IsIgnoredVersion ? "恢复此版本提醒" : "忽略此版本";

    public Visibility CanUpdateToLatestVisibility => CanUpdateToLatest ? Visibility.Visible : Visibility.Collapsed;

    public string UpdateToLatestButtonText => LatestRelease is { } r && !string.IsNullOrWhiteSpace(r.TagName)
        ? $"更新当前版本为 {r.TagName}"
        : "更新当前版本";

    public List<ReleaseAsset> Assets => LatestRelease?.Assets ?? EmptyAssets;

    /// <summary>自动匹配当前平台（Windows x64）最合适的下载附件；没有可信候选时为 null。</summary>
    public ReleaseAsset? RecommendedAsset => AssetRecommender.PickRecommended(Assets);

    public bool HasRecommendedAsset => RecommendedAsset is not null;

    public Visibility RecommendedAssetVisibility => HasRecommendedAsset ? Visibility.Visible : Visibility.Collapsed;

    public string RecommendedAssetDisplay => RecommendedAsset is { } asset
        ? $"推荐附件（自动匹配 Windows x64）: {asset.Name}"
        : "";

    public string AssetsCountDisplay => LatestRelease is null ? "" : $"共 {LatestRelease.Assets.Count} 个";

    public string CurrentVersionDisplay => string.IsNullOrWhiteSpace(CurrentVersion) ? "—" : CurrentVersion;

    /// <summary>详情区展示的“当前版本”行。</summary>
    public string CurrentVersionLine => $"当前版本: {CurrentVersionDisplay}";

    /// <summary>详情区展示的“本机版本”行（最近一次本地检测结果）。</summary>
    public string LocalVersionLine
    {
        get
        {
            if (string.IsNullOrWhiteSpace(LocalDetectedVersion)) return "本机版本: 未检测";
            var time = LocalVersionCheckedAt is { } t ? $"（检测于 {t.ToLocalTime():yyyy-MM-dd HH:mm}）" : "";
            return $"本机版本: {LocalDetectedVersion}{time}";
        }
    }

    /// <summary>详情区展示的本地安装位置。</summary>
    public string LocalSourcePathLine => string.IsNullOrWhiteSpace(LocalSourcePath)
        ? "本地位置: 未识别"
        : $"本地位置: {LocalSourcePath}";

    /// <summary>详情区展示的本地版本识别依据。</summary>
    public string LocalEvidenceLine => string.IsNullOrWhiteSpace(LocalVersionEvidence)
        ? ""
        : $"识别依据: {LocalVersionEvidence}";

    public Visibility LocalEvidenceVisibility => string.IsNullOrWhiteSpace(LocalVersionEvidence)
        ? Visibility.Collapsed
        : Visibility.Visible;

    public bool HasLocalVersionNotice => !string.IsNullOrWhiteSpace(LocalVersionNotice);

    public Visibility LocalVersionNoticeVisibility => HasLocalVersionNotice ? Visibility.Visible : Visibility.Collapsed;

    public string HeaderTitle => LatestRelease is { } r
        ? $"{Name} - {(string.IsNullOrWhiteSpace(r.TagName) ? r.Name : r.TagName)}"
        : Name;

    public string AuthorDisplay => LatestRelease is null
        ? ""
        : $"发布者: {(string.IsNullOrWhiteSpace(LatestRelease.AuthorLogin) ? "未知" : LatestRelease.AuthorLogin)}";

    public string PublishedAtDisplay => LatestRelease is { PublishedAt: var t } && t != default
        ? $"发布时间: {t.ToLocalTime():yyyy-MM-dd HH:mm}"
        : "";

    /// <summary>“发布者 / 发布时间”合并行。</summary>
    public string MetaLine => string.Join("    ", new[] { AuthorDisplay, PublishedAtDisplay }.Where(s => s.Length > 0));

    public string HtmlUrl => LatestRelease?.HtmlUrl ?? "";

    /// <summary>GitHub 上的原始更新说明（Markdown）。</summary>
    public string OriginalBodyMarkdown => LatestRelease?.Body ?? "";

    public bool HasOriginalBody => !string.IsNullOrWhiteSpace(LatestRelease?.Body);

    /// <summary>当前展示的更新说明：显示译文时取译文，否则取原文。</summary>
    public string BodyMarkdown
    {
        get
        {
            // 流式翻译中：实时显示已收到的译文片段
            if (IsTranslating && !string.IsNullOrWhiteSpace(PartialTranslation)) return PartialTranslation!;
            if (ShowTranslation && HasTranslation) return TranslatedBody!;
            return HasOriginalBody ? OriginalBodyMarkdown : "暂无更新说明";
        }
    }

    public bool HasPartialTranslation => !string.IsNullOrWhiteSpace(PartialTranslation);

    public Visibility PartialTranslationVisibility =>
        IsTranslating && HasPartialTranslation ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>流式翻译状态文案（显示在更新说明标题下方）。</summary>
    public string TranslationProgressText
    {
        get
        {
            if (!IsTranslating) return "";
            var chunks = TranslationChunksTotal > 1
                ? (TranslationChunksDone > 0
                    ? $"已完成 {TranslationChunksDone}/{TranslationChunksTotal} 段"
                    : $"共 {TranslationChunksTotal} 段并行翻译中")
                : "";
            var chars = TranslationReceivedChars > 0 ? $"已接收 {TranslationReceivedChars} 字符" : "";
            var detail = string.Join("，", new[] { chunks, chars }.Where(s => s.Length > 0));
            return detail.Length > 0 ? $"正在翻译（实时预览）：{detail}…" : "正在翻译（实时预览）…";
        }
    }

    public bool HasTranslation => !string.IsNullOrWhiteSpace(TranslatedBody);

    public Visibility HasTranslationVisibility => HasTranslation && !IsTranslating ? Visibility.Visible : Visibility.Collapsed;

    public Visibility IsTranslatingVisibility => IsTranslating ? Visibility.Visible : Visibility.Collapsed;

    public bool HasTranslationError => !string.IsNullOrWhiteSpace(TranslationError);

    public Visibility TranslationErrorVisibility => HasTranslationError ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>是否正在展示 AI 译文（用于显示“由 AI 翻译”提示）。</summary>
    public bool IsShowingTranslation => (IsTranslating && HasPartialTranslation) || (ShowTranslation && HasTranslation);

    public Visibility AiNoticeVisibility => IsShowingTranslation ? Visibility.Visible : Visibility.Collapsed;

    public bool CanTranslate => HasOriginalBody && !IsTranslating;

    public string TranslateButtonText => IsTranslating ? "翻译中..." : HasTranslation ? "重新翻译" : "AI 翻译";

    public string TranslationToggleText => ShowTranslation ? "查看原文" : "查看译文";

    /// <summary>开始翻译：清空上一次的流式预览与进度，进入翻译中状态。</summary>
    public void BeginTranslation()
    {
        TranslationError = null;
        PartialTranslation = null;
        TranslationChunksDone = 0;
        TranslationChunksTotal = 0;
        TranslationReceivedChars = 0;
        ShowTranslation = true;
        IsTranslating = true;
    }

    /// <summary>接收流式翻译快照（约 250ms 一次，UI 线程调用）。</summary>
    public void UpdateTranslationProgress(string partialText, int completedChunks, int totalChunks, int receivedChars)
    {
        if (!IsTranslating) return;
        TranslationChunksDone = completedChunks;
        TranslationChunksTotal = totalChunks;
        TranslationReceivedChars = receivedChars;
        PartialTranslation = partialText;
    }

    /// <summary>写入最终译文并切换到译文显示。</summary>
    public void ApplyTranslation(string translated)
    {
        PartialTranslation = null;
        TranslatedBody = translated;
        TranslationError = null;
        ShowTranslation = true;
        IsTranslating = false;
    }

    /// <summary>记录翻译失败；已有译文时保留旧译文。</summary>
    public void FailTranslation(string error)
    {
        TranslationError = error;
        PartialTranslation = null;
        IsTranslating = false;
    }

    private void RaiseTranslationProperties()
    {
        OnPropertyChanged(nameof(HasTranslation));
        OnPropertyChanged(nameof(HasTranslationVisibility));
        OnPropertyChanged(nameof(IsTranslatingVisibility));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(IsBusyVisibility));
        OnPropertyChanged(nameof(HasTranslationError));
        OnPropertyChanged(nameof(TranslationErrorVisibility));
        OnPropertyChanged(nameof(IsShowingTranslation));
        OnPropertyChanged(nameof(AiNoticeVisibility));
        OnPropertyChanged(nameof(CanTranslate));
        OnPropertyChanged(nameof(TranslateButtonText));
        OnPropertyChanged(nameof(TranslationToggleText));
        OnPropertyChanged(nameof(HasPartialTranslation));
        OnPropertyChanged(nameof(PartialTranslationVisibility));
        OnPropertyChanged(nameof(TranslationProgressText));
        OnPropertyChanged(nameof(BodyMarkdown));
    }

    public string StatusText => Status switch
    {
        UpdateStatus.UpdateAvailable => IsPrerelease ? "发现预发布版本!" : "发现新版本!",
        UpdateStatus.Ignored => "已忽略此版本",
        UpdateStatus.UpToDate => "已是最新版本",
        UpdateStatus.AheadOfLatest => "当前版本高于最新发布",
        UpdateStatus.Error => "检查失败",
        _ => LatestRelease is null ? "尚未检查" : "未设置当前版本",
    };

    public string StatusGlyph => Status switch
    {
        UpdateStatus.UpdateAvailable => "\uE7BA", // Warning
        UpdateStatus.Ignored => "\uE738",         // Remove / 忽略
        UpdateStatus.UpToDate => "\uE73E",        // CheckMark
        UpdateStatus.AheadOfLatest => "\uE946",   // Info
        UpdateStatus.Error => "\uE783",           // Error
        _ => "\uE946",
    };

    public Brush StatusBrush => Status switch
    {
        UpdateStatus.UpdateAvailable => RedBrush,
        UpdateStatus.Ignored => GrayBrush,
        UpdateStatus.UpToDate => GreenBrush,
        UpdateStatus.AheadOfLatest => BlueBrush,
        UpdateStatus.Error => RedBrush,
        _ => GrayBrush,
    };

    public string LastCheckedDisplay => LastCheckedAt is { } t
        ? $"上次检查: {t.ToLocalTime():yyyy-MM-dd HH:mm}"
        : "尚未检查";

    // ── 状态重算 ───────────────────────────────────────────────────

    /// <summary>根据最新 Release 的 Tag 与用户当前版本比较，得出更新状态。</summary>
    public void RecalculateStatus()
    {
        if (LatestRelease is null || string.IsNullOrWhiteSpace(CurrentVersion))
        {
            Status = UpdateStatus.Unknown;
            return;
        }

        var cmp = VersionComparer.Compare(LatestRelease.TagName, CurrentVersion);
        if (cmp > 0)
            Status = IsIgnoredVersion ? UpdateStatus.Ignored : UpdateStatus.UpdateAvailable;
        else
            Status = cmp == 0 ? UpdateStatus.UpToDate : UpdateStatus.AheadOfLatest;
    }

    /// <summary>
    /// 把当前版本提升到最新 Release 的 Tag（用户确认已升级到该版本后使用）。
    /// 只修改本地记录的版本号并重算状态，不触发下载/安装。
    /// </summary>
    public bool ApplyLatestVersion()
    {
        if (LatestRelease is null || string.IsNullOrWhiteSpace(LatestRelease.TagName)) return false;

        var tag = LatestRelease.TagName.Trim();
        Config.IgnoredVersion = null;
        if (string.Equals(CurrentVersion, tag, StringComparison.Ordinal)) return false;

        CurrentVersion = tag;
        return true;
    }

    /// <summary>忽略当前最新版本 / 恢复提醒。返回切换后的状态。</summary>
    public bool ToggleIgnoredVersion()
    {
        if (LatestRelease is null || string.IsNullOrWhiteSpace(LatestRelease.TagName)) return false;

        var tag = LatestRelease.TagName.Trim();
        if (IsIgnoredVersion)
            Config.IgnoredVersion = null;
        else
            Config.IgnoredVersion = tag;
        RecalculateStatus();
        RaiseStatusProperties();
        return IsIgnoredVersion;
    }

    /// <summary>清空运行期译文与翻译状态（清空本地缓存后调用）。</summary>
    public void ResetTranslation()
    {
        IsTranslating = false;
        TranslatedBody = null;
        PartialTranslation = null;
        TranslationError = null;
        ShowTranslation = false;
        TranslationChunksDone = 0;
        TranslationChunksTotal = 0;
        TranslationReceivedChars = 0;
    }

    /// <summary>替换配置并重新载入全部显示字段（编辑项目后使用）。</summary>
    public void ApplyConfig(ProjectConfig config)
    {
        Config = config;
        ReloadFromConfig();
    }

    /// <summary>编辑仓库/预发布选项后，从 Config 重新载入全部显示字段。</summary>
    public void ReloadFromConfig()
    {
        ErrorMessage = null;
        Name = Config.Name;
        RepoFullName = Config.RepoFullName;
        CurrentVersion = Config.CurrentVersion;
        IncludePrerelease = Config.IncludePrerelease;
        LatestRelease = Config.CachedRelease;
        LastCheckedAt = Config.LastCheckedAt;
        LocalDetectedVersion = Config.LocalDetectedVersion ?? "";
        LocalVersionEvidence = Config.LocalVersionEvidence ?? "";
        LocalSourcePath = Config.LocalSourcePath ?? "";
        LocalVersionCheckedAt = Config.LocalVersionCheckedAt;
        LocalVersionNotice = null;
        RecalculateStatus();
        RaiseReleaseDependent();
        RaiseStatusProperties();
    }

    private void RaiseReleaseDependent()
    {
        OnPropertyChanged(nameof(HasRelease));
        OnPropertyChanged(nameof(HasAssets));
        OnPropertyChanged(nameof(HasNoAssets));
        OnPropertyChanged(nameof(HasNoAssetsVisibility));
        OnPropertyChanged(nameof(Assets));
        OnPropertyChanged(nameof(AssetsCountDisplay));
        OnPropertyChanged(nameof(RecommendedAsset));
        OnPropertyChanged(nameof(HasRecommendedAsset));
        OnPropertyChanged(nameof(RecommendedAssetVisibility));
        OnPropertyChanged(nameof(RecommendedAssetDisplay));
        OnPropertyChanged(nameof(HeaderTitle));
        OnPropertyChanged(nameof(AuthorDisplay));
        OnPropertyChanged(nameof(PublishedAtDisplay));
        OnPropertyChanged(nameof(MetaLine));
        OnPropertyChanged(nameof(HtmlUrl));
        OnPropertyChanged(nameof(OriginalBodyMarkdown));
        OnPropertyChanged(nameof(HasOriginalBody));
        OnPropertyChanged(nameof(BodyMarkdown));
        OnPropertyChanged(nameof(CanTranslate));
        RaiseStatusProperties();
    }

    private void RaiseStatusProperties()
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsPrerelease));
        OnPropertyChanged(nameof(IsPrereleaseVisibility));
        OnPropertyChanged(nameof(StatusGlyph));
        OnPropertyChanged(nameof(StatusBrush));
        OnPropertyChanged(nameof(IsIgnoredVersion));
        OnPropertyChanged(nameof(CanUpdateToLatest));
        OnPropertyChanged(nameof(CanUpdateToLatestVisibility));
        OnPropertyChanged(nameof(UpdateToLatestButtonText));
        OnPropertyChanged(nameof(CanToggleIgnore));
        OnPropertyChanged(nameof(CanToggleIgnoreVisibility));
        OnPropertyChanged(nameof(ToggleIgnoreButtonText));
    }

    // ── 属性变更同步到 Config 与派生属性 ────────────────────────────

    partial void OnNameChanged(string value)
    {
        Config.Name = value;
        OnPropertyChanged(nameof(HeaderTitle));
    }

    partial void OnRepoFullNameChanged(string value)
    {
        var parts = value.Split('/', 2);
        if (parts.Length == 2)
        {
            Config.Owner = parts[0];
            Config.Repo = parts[1];
        }
    }

    partial void OnCurrentVersionChanged(string value)
    {
        Config.CurrentVersion = value;
        OnPropertyChanged(nameof(CurrentVersionDisplay));
        OnPropertyChanged(nameof(CurrentVersionLine));
        RecalculateStatus();
        RaiseStatusProperties();
    }

    partial void OnIncludePrereleaseChanged(bool value) => Config.IncludePrerelease = value;

    partial void OnLocalDetectedVersionChanged(string value)
    {
        Config.LocalDetectedVersion = string.IsNullOrWhiteSpace(value) ? null : value;
        OnPropertyChanged(nameof(LocalVersionLine));
    }

    partial void OnLocalVersionEvidenceChanged(string value)
    {
        Config.LocalVersionEvidence = string.IsNullOrWhiteSpace(value) ? null : value;
        OnPropertyChanged(nameof(LocalEvidenceLine));
        OnPropertyChanged(nameof(LocalEvidenceVisibility));
    }

    partial void OnLocalSourcePathChanged(string value)
    {
        Config.LocalSourcePath = string.IsNullOrWhiteSpace(value) ? null : value;
        OnPropertyChanged(nameof(LocalSourcePathLine));
    }

    partial void OnLocalVersionCheckedAtChanged(DateTimeOffset? value)
    {
        Config.LocalVersionCheckedAt = value;
        OnPropertyChanged(nameof(LocalVersionLine));
    }

    partial void OnLocalVersionNoticeChanged(string? value)
    {
        OnPropertyChanged(nameof(HasLocalVersionNotice));
        OnPropertyChanged(nameof(LocalVersionNoticeVisibility));
    }

    partial void OnLatestReleaseChanged(ReleaseSnapshot? value)
    {
        Config.CachedRelease = value;
        // 更新说明随 Release 变化，旧的译文、流式预览与错误不再适用
        TranslatedBody = null;
        TranslationError = null;
        PartialTranslation = null;
        TranslationChunksDone = 0;
        TranslationChunksTotal = 0;
        TranslationReceivedChars = 0;
        ShowTranslation = false;
        RecalculateStatus();
        RaiseReleaseDependent();
        RaiseTranslationProperties();
    }

    partial void OnTranslatedBodyChanged(string? value) => RaiseTranslationProperties();

    partial void OnIsTranslatingChanged(bool value) => RaiseTranslationProperties();

    partial void OnTranslationErrorChanged(string? value) => RaiseTranslationProperties();

    partial void OnShowTranslationChanged(bool value) => RaiseTranslationProperties();

    partial void OnPartialTranslationChanged(string? value)
    {
        OnPropertyChanged(nameof(HasPartialTranslation));
        OnPropertyChanged(nameof(PartialTranslationVisibility));
        OnPropertyChanged(nameof(BodyMarkdown));
        OnPropertyChanged(nameof(IsShowingTranslation));
        OnPropertyChanged(nameof(AiNoticeVisibility));
    }

    partial void OnTranslationChunksDoneChanged(int value) => OnPropertyChanged(nameof(TranslationProgressText));

    partial void OnTranslationChunksTotalChanged(int value) => OnPropertyChanged(nameof(TranslationProgressText));

    partial void OnTranslationReceivedCharsChanged(int value) => OnPropertyChanged(nameof(TranslationProgressText));

    partial void OnLastCheckedAtChanged(DateTimeOffset? value)
    {
        Config.LastCheckedAt = value;
        OnPropertyChanged(nameof(LastCheckedDisplay));
    }

    partial void OnErrorMessageChanged(string? value)
    {
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(HasErrorVisibility));
    }

    partial void OnIsCheckingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsCheckingVisibility));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(IsBusyVisibility));
    }

    partial void OnStatusChanged(UpdateStatus value) => RaiseStatusProperties();
}
