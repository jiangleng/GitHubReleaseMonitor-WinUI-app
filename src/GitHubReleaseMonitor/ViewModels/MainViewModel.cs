using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using GitHubReleaseMonitor.Models;
using GitHubReleaseMonitor.Services;
using Microsoft.UI.Xaml;

namespace GitHubReleaseMonitor.ViewModels;

/// <summary>
/// 主窗口视图模型：持有项目集合、选中项、检查调度与状态栏文本。
/// 所有 UI 状态更新都发生在 UI 线程（await 未使用 ConfigureAwait(false)）。
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private const int MaxConcurrentChecks = 4;

    private readonly GitHubService _github;
    private readonly ProjectStore _projectStore;
    private readonly SettingsStore _settingsStore;
    private readonly AiTranslationService _translator = new();
    private readonly TranslationCacheStore _translationCache = new();
    private readonly LocalSoftwareScanner _localScanner;
    private readonly NotificationStore _notificationStore;
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    public ObservableCollection<ProjectItemViewModel> Projects { get; } = new();

    /// <summary>按搜索词与状态筛选后绑定到左侧列表的项目集合。</summary>
    public ObservableCollection<ProjectItemViewModel> VisibleProjects { get; } = new();

    /// <summary>本机通知历史（最新在前），绑定到通知中心与未读计数。</summary>
    public ObservableCollection<AppNotification> Notifications { get; } = new();

    [ObservableProperty] private int _unreadNotificationCount;

    public AppSettings Settings { get; private set; } = new();

    [ObservableProperty] private ProjectItemViewModel? _selectedProject;
    [ObservableProperty] private bool _isCheckingAll;
    [ObservableProperty] private string _statusText = "就绪";
    [ObservableProperty] private string _summaryText = "0 个项目";
    [ObservableProperty] private string _searchText = "";

    /// <summary>0=全部，1=有新版本，2=已忽略，3=检查失败，4=已是最新版本。</summary>
    [ObservableProperty] private int _filterIndex;
    [ObservableProperty] private string _rateLimitText = "";

    public MainViewModel()
        : this(new GitHubService(), new ProjectStore(), new SettingsStore())
    {
    }

    public MainViewModel(GitHubService github, ProjectStore projectStore, SettingsStore settingsStore, NotificationStore? notificationStore = null)
    {
        _github = github;
        _projectStore = projectStore;
        _settingsStore = settingsStore;
        _notificationStore = notificationStore ?? new NotificationStore();
        _localScanner = new LocalSoftwareScanner(github);
    }

    public string NotificationButtonText => UnreadNotificationCount > 0 ? $"通知 ({UnreadNotificationCount})" : "通知";

    public bool HasNotifications => Notifications.Count > 0;

    partial void OnUnreadNotificationCountChanged(int value)
    {
        OnPropertyChanged(nameof(NotificationButtonText));
    }

    // ── 绑定到工具栏 / 空状态显隐的布尔属性 ───────────────────────

    public bool HasSelection => SelectedProject is not null;

    public bool IsEmptyState => SelectedProject is null;

    public bool HasFilter => !string.IsNullOrWhiteSpace(SearchText) || FilterIndex != 0;

    public string EmptyStateTitle => Projects.Count == 0 ? "还没有监控任何项目" : "没有符合条件的项目";

    public string EmptyStateDescription => Projects.Count == 0
        ? "点击“添加项目”，输入 GitHub 仓库的 owner/repo 即可开始监控其 Release。"
        : HasFilter
            ? "当前搜索或筛选没有匹配结果，请调整条件或点击“清除”。"
            : "请在左侧选择一个项目查看详情。";

    public Visibility RateLimitVisibility => string.IsNullOrWhiteSpace(RateLimitText) ? Visibility.Collapsed : Visibility.Visible;

    // 供 XAML 直接绑定的 Visibility 属性（Window 根 x:Bind 无法使用 Converter 查找根）
    public Visibility HasSelectionVisibility => HasSelection ? Visibility.Visible : Visibility.Collapsed;

    public Visibility IsEmptyStateVisibility => IsEmptyState ? Visibility.Visible : Visibility.Collapsed;

    public Visibility IsCheckingAllVisibility => IsCheckingAll ? Visibility.Visible : Visibility.Collapsed;

    public bool CanCheck => !IsCheckingAll;

    public bool CanEditSelected => !IsCheckingAll && SelectedProject is not null;

    public bool CanCheckSelected => !IsCheckingAll && SelectedProject is not null;

    // ── 初始化 ────────────────────────────────────────────────────

    public async Task InitializeAsync()
    {
        Settings = await _settingsStore.LoadAsync();
        _localScanner.ApiBaseUrl = Settings.GitHubApiBaseUrl;
        await LoadNotificationsAsync();

        var configs = await _projectStore.LoadAsync();
        Projects.Clear();
        foreach (var config in configs)
            Projects.Add(new ProjectItemViewModel(config));

        RefreshVisibleProjects();
        SelectedProject = VisibleProjects.FirstOrDefault();
        RefreshSummary();
        AppLog.Info($"初始化完成: 项目数={Projects.Count}, AI启用={Settings.AiEnabled}, 目标语言={AiTranslationService.ResolveTargetLanguage(Settings)}, 缓存文件={_translationCache.FilePath}");

        if (Projects.Count == 0)
        {
            StatusText = "尚未添加项目。点击“添加项目”开始监控 GitHub Release";
            return;
        }

        if (Settings.CheckOnStartup)
            await CheckAllAsync();
        else
            StatusText = $"就绪，共 {Projects.Count} 个项目（已关闭启动时自动检查）";
    }

    public void ApplySettings(AppSettings settings)
    {
        Settings = settings;
        _localScanner.ApiBaseUrl = settings.GitHubApiBaseUrl;
        RefreshSummary();
    }

    /// <summary>AI 模型是否已启用且配置完整。</summary>
    public bool IsAiConfigured =>
        Settings.AiEnabled &&
        AiTranslationService.IsValidEndpoint(Settings.AiBaseUrl) &&
        !string.IsNullOrWhiteSpace(Settings.AiModel);

    /// <summary>
    /// 使用已配置的 AI 模型翻译指定项目的更新说明：
    /// 先查「项目 + 版本 + 目标语言」本地缓存；未命中时流式并行翻译并实时预览，完成后写回缓存。
    /// </summary>
    public async Task TranslateAsync(ProjectItemViewModel item)
    {
        if (item.IsTranslating) return;
        if (!item.HasOriginalBody)
        {
            SetTranslationStatus(item, $"{item.Name} 暂无可翻译的更新说明", forceWhenIdle: true);
            return;
        }

        if (!IsAiConfigured)
        {
            SetTranslationStatus(item, "尚未配置 AI 模型，请先完成 AI 模型配置", forceWhenIdle: true);
            return;
        }

        var model = Settings.AiModel.Trim();
        var target = AiTranslationService.ResolveTargetLanguage(Settings);
        var configFingerprint = AiTranslationService.BuildConfigFingerprint(Settings);
        var repo = item.Config.RepoFullName;
        var tag = item.LatestRelease?.TagName?.Trim() ?? "";
        var original = item.OriginalBodyMarkdown;
        AppLog.Info($"AI 翻译请求: {repo}@{tag}, model={model}, target={target}, chars={original.Length}, hasMemoryTranslation={item.HasTranslation}");

        // 尚无内存译文时先查本地缓存；已有译文时点击“重新翻译”直接请求模型
        if (!item.HasTranslation && tag.Length > 0)
        {
            try
            {
                var cached = await _translationCache.TryGetAsync(repo, tag, target, original, configFingerprint);
                if (!string.IsNullOrWhiteSpace(cached))
                {
                    if (!item.IsTranslating && item.HasOriginalBody &&
                        string.Equals(item.LatestRelease?.TagName?.Trim(), tag, StringComparison.Ordinal))
                    {
                        item.ApplyTranslation(cached);
                        SetTranslationStatus(item, $"已从缓存加载 AI 译文: {item.Name}（{target}）", forceWhenIdle: true);
                        AppLog.Info($"AI 翻译缓存命中: {repo}@{tag}, target={target}, chars={cached.Length}");
                        return;
                    }
                }
                else
                {
                    AppLog.Info($"AI 翻译缓存未命中: {repo}@{tag}, target={target}");
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn($"读取翻译缓存失败: {ex.Message}");
            }
        }

        item.BeginTranslation();
        var stopwatch = Stopwatch.StartNew();
        SetTranslationStatus(item, $"正在使用 {model} 翻译「{item.Name}」的更新说明（流式）...");

        try
        {
            var progress = new Progress<string>(message => SetTranslationStatus(item, message));
            var partial = new Progress<TranslationPartial>(p =>
                item.UpdateTranslationProgress(p.PartialText, p.CompletedChunks, p.TotalChunks, p.ReceivedChars));
            var translated = await _translator.TranslateAsync(
                original, Settings.Clone(), progress, partial, CancellationToken.None);
            item.ApplyTranslation(translated);

            if (tag.Length > 0)
            {
                await _translationCache.SetAsync(repo, tag, target, original, translated, model, configFingerprint);
                AppLog.Info($"AI 译文已写入缓存: {repo}@{tag}, target={target}, chars={translated.Length}");
            }

            SetTranslationStatus(item, $"AI 翻译完成: {item.Name}（模型 {model}，耗时 {stopwatch.Elapsed.TotalSeconds:0.0}s）", forceWhenIdle: true);
            AppLog.Info($"AI 翻译完成: {repo}@{tag}, elapsed={stopwatch.ElapsedMilliseconds}ms, chars={translated.Length}");
        }
        catch (Exception ex)
        {
            item.FailTranslation(ex.Message);
            SetTranslationStatus(item, $"AI 翻译失败: {item.Name}: {ex.Message}", forceWhenIdle: true);
            AppLog.Warn($"AI 翻译失败: {repo}@{tag}, elapsed={stopwatch.ElapsedMilliseconds}ms, error={ex.Message}");
        }
        finally
        {
            if (item.IsTranslating) item.IsTranslating = false;
        }
    }

    /// <summary>尝试为指定项目自动加载「项目 + 版本 + 目标语言」缓存中的译文（后台查缓存，命中后回填到选中项）。</summary>
    private async Task TryLoadCachedTranslationAsync(ProjectItemViewModel item)
    {
        try
        {
            if (!Settings.AiEnabled || item.IsTranslating || item.HasTranslation || !item.HasOriginalBody) return;
            var tag = item.LatestRelease?.TagName?.Trim() ?? "";
            if (tag.Length == 0) return;

            var target = AiTranslationService.ResolveTargetLanguage(Settings);
            var configFingerprint = AiTranslationService.BuildConfigFingerprint(Settings);
            var original = item.OriginalBodyMarkdown;
            var repo = item.Config.RepoFullName;
            var cached = await _translationCache.TryGetAsync(repo, tag, target, original, configFingerprint);
            if (string.IsNullOrWhiteSpace(cached)) return;

            if (!ReferenceEquals(SelectedProject, item) || item.IsTranslating || item.HasTranslation || !item.HasOriginalBody) return;
            if (!string.Equals(item.LatestRelease?.TagName?.Trim(), tag, StringComparison.Ordinal)) return;
            if (!Settings.AiEnabled || !string.Equals(AiTranslationService.ResolveTargetLanguage(Settings), target, StringComparison.Ordinal)) return;

            item.ApplyTranslation(cached);
            AppLog.Info($"AI 译文缓存命中: {repo}@{tag}, target={target}, chars={cached.Length}（自动加载）");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"自动加载翻译缓存失败: {ex.Message}");
        }
    }

    /// <summary>记录当前状态栏文字对应的后台翻译项目，用于切换项目时清理过期进度。</summary>
    private ProjectItemViewModel? _translationStatusItem;

    public void SetStatus(string text)
    {
        _translationStatusItem = null;
        StatusText = text;
    }

    private void ShowTranslationStatus(ProjectItemViewModel item, string text)
    {
        _translationStatusItem = item;
        StatusText = text;
    }

    /// <summary>
    /// 翻译状态只在用户正看着对应项目时更新状态栏，避免后台项目的进度覆盖当前查看项目的状态。
    /// 完成/失败等结果（forceWhenIdle）可在当前项目未翻译时提示，但不打断正在进行的翻译。
    /// </summary>
    private void SetTranslationStatus(ProjectItemViewModel item, string text, bool forceWhenIdle = false)
    {
        if (ReferenceEquals(SelectedProject, item))
        {
            ShowTranslationStatus(item, text);
            return;
        }

        if (forceWhenIdle && !(SelectedProject?.IsTranslating ?? false))
            ShowTranslationStatus(item, text);
    }

    public void RefreshSummary()
    {
        RefreshVisibleProjects();

        if (Projects.Count == 0)
        {
            SummaryText = "0 个项目";
            return;
        }

        var updates = Projects.Count(p => p.Status == UpdateStatus.UpdateAvailable);
        var errors = Projects.Count(p => p.Status == UpdateStatus.Error);
        var pending = Projects.Count(p =>
        {
            if (p.Status != UpdateStatus.UpdateAvailable) return false;
            var tag = p.LatestRelease?.TagName?.Trim() ?? "";
            return tag.Length > 0 && !Settings.IsUpdateAcknowledged(p.Config.RepoFullName, tag);
        });
        var text = $"共 {Projects.Count} 个项目";
        if (updates > 0) text += $" · {updates} 个有新版本";
        if (errors > 0) text += $" · {errors} 个项目检查失败";
        if (pending > 0) text += $" · {pending} 个待确认提醒";
        if (HasFilter) text += $" · 筛选显示 {VisibleProjects.Count} 个";
        SummaryText = text;
    }

    /// <summary>按搜索词与状态筛选重建 VisibleProjects，并修正选中项。</summary>
    public void RefreshVisibleProjects()
    {
        var filtered = Projects.Where(MatchesFilter).ToList();
        VisibleProjects.Clear();
        foreach (var item in filtered) VisibleProjects.Add(item);

        if (SelectedProject is not null && !VisibleProjects.Contains(SelectedProject))
            SelectedProject = VisibleProjects.FirstOrDefault();
        else if (SelectedProject is null && VisibleProjects.Count > 0)
            SelectedProject = VisibleProjects[0];

        OnPropertyChanged(nameof(HasFilter));
        OnPropertyChanged(nameof(EmptyStateTitle));
        OnPropertyChanged(nameof(EmptyStateDescription));
    }

    private bool MatchesFilter(ProjectItemViewModel item)
    {
        var query = SearchText.Trim();
        if (query.Length > 0)
        {
            var tag = item.LatestRelease?.TagName ?? "";
            var matched =
                item.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.RepoFullName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.CurrentVersion.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.LocalDetectedVersion.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                tag.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.LocalSourcePath.Contains(query, StringComparison.OrdinalIgnoreCase);
            if (!matched) return false;
        }

        return FilterIndex switch
        {
            1 => item.Status == UpdateStatus.UpdateAvailable,
            2 => item.Status == UpdateStatus.Ignored,
            3 => item.Status == UpdateStatus.Error,
            4 => item.Status == UpdateStatus.UpToDate,
            _ => true,
        };
    }

    /// <summary>选中指定项目（例如点击托盘更新通知时）；若当前筛选将其隐藏则先清除筛选。</summary>
    public void SelectProject(ProjectItemViewModel item)
    {
        if (!Projects.Contains(item)) return;
        if (!VisibleProjects.Contains(item))
        {
            SearchText = "";
            FilterIndex = 0;
        }
        SelectedProject = item;
        RefreshSummary();
    }

    /// <summary>按项目 Id 选中项目（点击托盘更新提醒时使用）。</summary>
    public void SelectProjectById(Guid projectId)
    {
        var item = Projects.FirstOrDefault(p => p.Config.Id == projectId);
        if (item is not null) SelectProject(item);
    }

    /// <summary>清空搜索词与状态筛选。</summary>
    public void ClearFilters()
    {
        SearchText = "";
        FilterIndex = 0;
    }

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasFilter));
        RefreshSummary();
    }

    partial void OnFilterIndexChanged(int value)
    {
        OnPropertyChanged(nameof(HasFilter));
        RefreshSummary();
    }

    partial void OnRateLimitTextChanged(string value) => OnPropertyChanged(nameof(RateLimitVisibility));

    // ── 项目增删与持久化 ──────────────────────────────────────────

    public ProjectItemViewModel AddProject(ProjectConfig config)
    {
        var item = new ProjectItemViewModel(config);
        Projects.Add(item);
        RefreshSummary();
        SelectProject(item);
        return item;
    }

    public void RemoveProject(ProjectItemViewModel item)
    {
        var index = Projects.IndexOf(item);
        if (index < 0) return;

        Projects.Remove(item);
        if (ReferenceEquals(SelectedProject, item))
            SelectedProject = Projects.Count == 0 ? null : Projects[Math.Min(index, Projects.Count - 1)];
        RefreshSummary();
    }

    public async Task SaveProjectsAsync()
    {
        await _saveGate.WaitAsync();
        try
        {
            var snapshot = Projects.Select(p => p.Config).ToList();
            await _projectStore.SaveAsync(snapshot);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    public Task SaveSettingsAsync() => _settingsStore.SaveAsync(Settings);

    // ── 通知中心 ──────────────────────────────────────────────────

    private async Task LoadNotificationsAsync()
    {
        try
        {
            var stored = await _notificationStore.LoadAsync();
            Notifications.Clear();
            foreach (var notification in stored)
                Notifications.Add(notification);
            RecountNotifications();
            OnPropertyChanged(nameof(HasNotifications));
            AppLog.Info($"通知历史已加载: 共 {Notifications.Count} 条, 未读 {UnreadNotificationCount} 条, 文件={_notificationStore.FilePath}");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"加载通知历史失败: {ex.Message}");
        }
    }

    private void RecountNotifications()
    {
        UnreadNotificationCount = Notifications.Count(n => !n.IsRead);
    }

    public bool IsNotificationKindEnabled(string kind) => kind switch
    {
        NotificationKinds.UpdateAvailable => Settings.NotifyOnNewVersion,
        NotificationKinds.DownloadCompleted => Settings.NotifyOnDownloadCompleted,
        NotificationKinds.DownloadFailed => Settings.NotifyOnDownloadFailed,
        NotificationKinds.CheckFailed => Settings.NotifyOnCheckFailed,
        _ => true,
    };

    private async Task SaveNotificationsAsync()
    {
        try
        {
            await _notificationStore.SaveAsync(Notifications.ToList());
        }
        catch (Exception ex)
        {
            AppLog.Warn($"保存通知历史失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 写入一条通知历史；若该类型在设置中被关闭，或相同 DedupKey 已存在，则跳过。
    /// 返回是否新增了通知。
    /// </summary>
    public async Task<bool> AddNotificationAsync(string kind, string title, string message, Guid? projectId = null, string? dedupKey = null)
    {
        if (!IsNotificationKindEnabled(kind)) return false;

        var key = (dedupKey ?? "").Trim();
        if (key.Length > 0 && Notifications.Any(n => string.Equals(n.DedupKey, key, StringComparison.OrdinalIgnoreCase)))
            return false;

        var notification = new AppNotification
        {
            Kind = kind,
            Title = title,
            Message = message,
            ProjectId = projectId,
            DedupKey = key,
            CreatedAt = DateTimeOffset.Now,
        };
        Notifications.Insert(0, notification);
        while (Notifications.Count > 100)
            Notifications.RemoveAt(Notifications.Count - 1);

        RecountNotifications();
        OnPropertyChanged(nameof(HasNotifications));
        await SaveNotificationsAsync();
        AppLog.Info($"通知已写入: kind={kind}, title={title}, projectId={projectId?.ToString() ?? "-"}, unread={UnreadNotificationCount}");
        return true;
    }

    public async Task MarkNotificationReadAsync(AppNotification notification)
    {
        if (notification.IsRead) return;
        notification.IsRead = true;
        RecountNotifications();
        await SaveNotificationsAsync();
        AppLog.Info($"通知已标为已读: {notification.Title}, 未读={UnreadNotificationCount}");
    }

    /// <summary>用户确认新版本提醒后，把对应“发现新版本”通知一并标为已读。</summary>
    public async Task MarkUpdateNotificationsReadAsync(IEnumerable<(string Repo, string Tag)> updates)
    {
        var keys = updates.Select(u => $"update:{u.Repo}@{u.Tag}").ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (keys.Count == 0) return;

        var changed = 0;
        foreach (var notification in Notifications)
        {
            if (notification.IsRead) continue;
            if (!string.Equals(notification.Kind, NotificationKinds.UpdateAvailable, StringComparison.Ordinal)) continue;
            if (!keys.Contains(notification.DedupKey)) continue;
            notification.IsRead = true;
            changed++;
        }
        if (changed == 0) return;

        RecountNotifications();
        await SaveNotificationsAsync();
        AppLog.Info($"更新通知已随确认标为已读: 数量={changed}, 未读={UnreadNotificationCount}");
    }

    public async Task MarkAllNotificationsReadAsync()
    {
        var changed = 0;
        foreach (var notification in Notifications)
        {
            if (notification.IsRead) continue;
            notification.IsRead = true;
            changed++;
        }
        RecountNotifications();
        if (changed > 0) await SaveNotificationsAsync();
        StatusText = changed > 0 ? $"已将 {changed} 条通知标为已读" : "没有未读通知";
        AppLog.Info($"全部通知标为已读: 数量={changed}");
    }

    public async Task ClearNotificationsAsync()
    {
        var count = Notifications.Count;
        Notifications.Clear();
        RecountNotifications();
        OnPropertyChanged(nameof(HasNotifications));
        await SaveNotificationsAsync();
        StatusText = count > 0 ? $"已清空 {count} 条通知记录" : "暂无通知记录";
        AppLog.Info($"通知历史已清空: 数量={count}");
    }

    private async Task NotifyCheckErrorsAsync(IReadOnlyList<ProjectItemViewModel> items)
    {
        if (!Settings.NotifyOnCheckFailed) return;
        var failed = items.Where(i => i.Status == UpdateStatus.Error && !string.IsNullOrWhiteSpace(i.ErrorMessage)).ToList();
        if (failed.Count == 0) return;

        var names = string.Join("；", failed.Take(3).Select(i => $"{i.Name}: {i.ErrorMessage}"));
        if (failed.Count > 3) names += $" 等 {failed.Count} 个项目";
        var fingerprint = string.Join("||", failed.Select(i => $"{i.RepoFullName}:{i.ErrorMessage}"));
        var dedupKey = $"checkfail:{DateTimeOffset.Now:yyyyMMdd}:{fingerprint}";
        var title = failed.Count == 1 ? $"检查失败：{failed[0].Name}" : $"检查失败：{failed.Count} 个项目";
        var projectId = failed.Count == 1 ? failed[0].Config.Id : (Guid?)null;
        await AddNotificationAsync(NotificationKinds.CheckFailed, title, names, projectId, dedupKey);
    }

    /// <summary>切换当前选中项目的“忽略此版本 / 恢复提醒”。</summary>
    public async Task ToggleSelectedIgnoredVersionAsync()
    {
        var item = SelectedProject;
        if (item is null || !item.CanToggleIgnore) return;

        var ignored = item.ToggleIgnoredVersion();
        var tag = item.LatestRelease?.TagName ?? "";
        AppLog.Info($"{(ignored ? "忽略版本" : "恢复版本提醒")}: {item.Name} ({item.RepoFullName}) tag={tag}");
        RefreshSummary();
        await SaveProjectsAsync();
        StatusText = ignored
            ? $"已忽略 {item.Name} 的版本 {tag}，不再提示更新与提醒（发布新版本后自动恢复）"
            : $"已恢复 {item.Name} 的版本 {tag} 提醒";
    }

    /// <summary>清空 AI 译文缓存（磁盘 + 内存中的译文显示）。</summary>
    public async Task<int> ClearTranslationCacheAsync()
    {
        var removed = await _translationCache.ClearAsync();
        foreach (var item in Projects)
        {
            if (!item.IsTranslating)
                item.ResetTranslation();
        }
        StatusText = $"已清空 AI 翻译缓存（{removed} 条）";
        return removed;
    }

    // ── 检查调度 ──────────────────────────────────────────────────

    public async Task CheckAllAsync()
    {
        if (IsCheckingAll) return;
        if (Projects.Count == 0)
        {
            StatusText = "没有可检查的项目，请先点击“添加项目”";
            return;
        }

        await RunCheckAsync(Projects.ToList(), "正在检查全部项目...", single: false);
    }

    public async Task CheckSelectedAsync()
    {
        if (IsCheckingAll) return;
        var item = SelectedProject;
        if (item is null)
        {
            StatusText = "请先在左侧选择一个项目";
            return;
        }

        await RunCheckAsync(new[] { item }, $"正在检查 {item.Name} ...", single: true);
    }

    /// <summary>检查指定的一批项目（例如扫描导入后立即检查），刷新状态栏。</summary>
    public async Task CheckItemsAsync(IReadOnlyList<ProjectItemViewModel> items)
    {
        if (IsCheckingAll || items.Count == 0) return;
        await RunCheckAsync(items, $"正在检查新导入的 {items.Count} 个项目...", single: false);
    }

    /// <summary>检查单个项目并刷新状态栏（用于新增 / 编辑后立即刷新）。</summary>
    public async Task CheckSingleAsync(ProjectItemViewModel item)
    {
        if (IsCheckingAll) return;
        await RunCheckAsync(new[] { item }, $"正在检查 {item.Name} ...", single: true);
    }

    private async Task RunCheckAsync(IReadOnlyList<ProjectItemViewModel> items, string startMessage, bool single)
    {
        IsCheckingAll = true;
        StatusText = startMessage;

        try
        {
            foreach (var item in items)
                item.LocalVersionNotice = null;

            // 检查前先同步本机已安装软件的版本：本地软件升级后自动把“当前版本”提升到本机版本
            var synced = await SyncLocalVersionsAsync(items);
            if (synced > 0)
                StatusText = $"{startMessage}（已同步 {synced} 个本地版本）";

            using var semaphore = new SemaphoreSlim(MaxConcurrentChecks);
            var token = Settings.GitHubToken;

            var tasks = items.Select(async item =>
            {
                await semaphore.WaitAsync();
                try
                {
                    await CheckItemAsync(item, token, CancellationToken.None);
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(tasks);
        }
        finally
        {
            IsCheckingAll = false;
        }

        await SaveProjectsAsync();

        if (single && items.Count == 1)
            UpdateStatusForSingle(items[0]);
        else
            UpdateStatusAfterBatch();

        await NotifyCheckErrorsAsync(items);
    }

    /// <summary>
    /// 检测本机已安装软件版本，并把它同步到已添加项目的当前版本（仅当本机版本更新或当前版本无效时）。
    /// 同步后会把 LocalSourcePath 记录到项目配置，后续检查直接读取该路径，避免重复全盘扫描。
    /// </summary>
    private async Task<int> SyncLocalVersionsAsync(IReadOnlyList<ProjectItemViewModel> items)
    {
        if (items.Count == 0) return 0;
        if (!Settings.SyncLocalVersionsOnCheck)
        {
            AppLog.Info("设置已关闭“检查时同步本机已安装版本”，跳过本地版本同步");
            return 0;
        }

        try
        {
            var matches = await _localScanner.DetectTrackedVersionsAsync(items.Select(i => i.Config).ToList());
            return ApplyLocalMatches(items, matches, manualRescan: false);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"同步本地软件版本失败: {ex.Message}");
            return 0;
        }
    }

    /// <summary>
    /// 手动重新扫描当前选中项目的本机版本：忽略 10 分钟扫描缓存，强制重新识别，并刷新详情展示与状态栏。
    /// </summary>
    public async Task RescanLocalVersionAsync(ProjectItemViewModel item)
    {
        if (IsCheckingAll) return;
        item.LocalVersionNotice = null;
        StatusText = $"正在重新扫描 {item.Name} 的本机版本...";
        try
        {
            var matches = await _localScanner.DetectTrackedVersionsAsync(new[] { item.Config }, forceRefresh: true);
            var synced = ApplyLocalMatches(new[] { item }, matches, manualRescan: true);
            await SaveProjectsAsync();

            if (matches.TryGetValue(item.Config.RepoFullName, out var match) && VersionComparer.IsValid(match.Version))
            {
                StatusText = synced > 0
                    ? $"{item.Name} 已同步本机版本 {item.LocalDetectedVersion}"
                    : $"{item.Name} 本机版本 {item.LocalDetectedVersion}，当前记录 {item.CurrentVersionDisplay}";
            }
            else
            {
                StatusText = $"未在本机识别到 {item.Name} 的安装";
            }
        }
        catch (Exception ex)
        {
            item.LocalVersionNotice = $"重新扫描失败：{ex.Message}";
            StatusText = $"{item.Name} 重新扫描本地版本失败：{ex.Message}";
            AppLog.Error("重新扫描本地版本失败", ex);
        }
    }

    /// <summary>把本地检测结果写入项目：更新详情元数据、本地路径，并在本机版本较新时同步当前版本。</summary>
    private int ApplyLocalMatches(
        IReadOnlyList<ProjectItemViewModel> items,
        Dictionary<string, LocalSoftwareScanner.LocalVersionInfo> matches,
        bool manualRescan)
    {
        var now = DateTimeOffset.Now;
        var synced = 0;

        foreach (var item in items)
        {
            if (!matches.TryGetValue(item.Config.RepoFullName, out var match) ||
                !VersionComparer.IsValid(match.Version))
            {
                item.LocalDetectedVersion = "";
                item.LocalVersionEvidence = "";
                item.LocalVersionCheckedAt = now;
                if (manualRescan)
                    item.LocalVersionNotice = "未在本机识别到该软件的安装位置，请手动确认是否已安装。";
                AppLog.Info($"本地版本未检测到: {item.Name} ({item.RepoFullName})");
                continue;
            }

            var local = match.Version.Trim();
            if (!string.IsNullOrWhiteSpace(match.SourcePath) &&
                !string.Equals(item.LocalSourcePath, match.SourcePath, StringComparison.OrdinalIgnoreCase))
            {
                item.LocalSourcePath = match.SourcePath;
            }

            item.LocalDetectedVersion = local;
            item.LocalVersionEvidence = match.Evidence ?? "";
            item.LocalVersionCheckedAt = now;

            var current = item.Config.CurrentVersion?.Trim() ?? "";
            var currentValid = VersionComparer.IsValid(current);
            var shouldUpdate = !currentValid || VersionComparer.IsNewer(local, current);
            if (!shouldUpdate)
            {
                if (currentValid && VersionComparer.Compare(local, current) < 0)
                {
                    AppLog.Info($"本地版本未同步（本机版本较旧）: {item.Name} ({item.RepoFullName}) 当前记录={current}, 本机={local}, 路径={match.SourcePath}");
                    if (manualRescan)
                        item.LocalVersionNotice = $"本机版本 {local} 低于当前记录 {current}，未自动降级。";
                }
                else if (manualRescan)
                {
                    item.LocalVersionNotice = $"本机版本 {local}，当前记录 {item.CurrentVersionDisplay}，无需更新。";
                }
                continue;
            }

            var old = item.CurrentVersion;
            item.CurrentVersion = local;
            synced++;
            item.LocalVersionNotice = $"已根据本地安装更新版本：{(string.IsNullOrWhiteSpace(old) ? "未设置" : old)} → {local}（依据：{match.Evidence}）";
            AppLog.Info($"本地版本同步: {item.Name} ({item.RepoFullName}) {old} -> {local}, 依据={match.Evidence}, 路径={match.SourcePath}");
        }

        return synced;
    }

    private async Task CheckItemAsync(ProjectItemViewModel item, string? token, CancellationToken ct)
    {
        item.IsChecking = true;
        item.ErrorMessage = null;

        try
        {
            var result = await _github.FetchLatestReleaseAsync(
                item.Config.Owner,
                item.Config.Repo,
                item.IncludePrerelease,
                item.Config.ETag,
                token,
                ct,
                apiBaseUrl: Settings.GitHubApiBaseUrl,
                lastModified: item.Config.LastModified);

            if (result.RateLimit is not null)
                ApplyRateLimit(result.RateLimit);

            if (result.Error is not null)
            {
                item.ErrorMessage = result.Error;
                item.Status = UpdateStatus.Error;
                return;
            }

            if (!result.NotModified && result.Release is not null)
            {
                // 赋值会同步 Config.CachedRelease 并重新计算更新状态
                item.LatestRelease = result.Release;
            }
            else
            {
                // 304：沿用本地缓存，只需重新比较版本
                item.RecalculateStatus();
            }

            if (!string.IsNullOrWhiteSpace(result.ETag))
                item.Config.ETag = result.ETag;
            if (!string.IsNullOrWhiteSpace(result.LastModified))
                item.Config.LastModified = result.LastModified;

            item.LastCheckedAt = DateTimeOffset.Now;

            // 最新 Release 已更新且该项处于选中状态时，尝试自动加载缓存译文
            if (ReferenceEquals(SelectedProject, item))
                _ = TryLoadCachedTranslationAsync(item);
        }
        finally
        {
            item.IsChecking = false;
        }
    }

    private void ApplyRateLimit(GitHubRateLimit rateLimit)
    {
        if (rateLimit.Remaining is null && rateLimit.Limit is null && rateLimit.ResetAt is null) return;
        var remaining = rateLimit.Remaining?.ToString() ?? "?";
        var limit = rateLimit.Limit?.ToString() ?? "?";
        var reset = rateLimit.ResetAt is { } t ? $"，{t.ToLocalTime():HH:mm} 重置" : "";
        RateLimitText = $"GitHub API 配额: {remaining}/{limit}{reset}";
        if (rateLimit.Remaining == 0)
            AppLog.Warn($"GitHub API 配额已耗尽: remaining=0, limit={limit}, resetAt={rateLimit.ResetAt:O}");
    }

    // ── 状态栏汇总文本 ────────────────────────────────────────────

    private void UpdateStatusForSingle(ProjectItemViewModel item)
    {
        var time = DateTimeOffset.Now.ToString("HH:mm");
        var tag = item.LatestRelease?.TagName ?? "";

        StatusText = item.ErrorMessage is not null
            ? $"检查失败: {item.Name} - {item.ErrorMessage}, 检查时间: {time}"
            : item.Status switch
            {
                UpdateStatus.UpdateAvailable => item.IsPrerelease
                    ? $"发现预发布版本: {item.Name} {tag}, 检查时间: {time}"
                    : $"发现新版本: {item.Name} {tag}, 检查时间: {time}",
                UpdateStatus.UpToDate => $"已是最新版本: {item.Name} {item.CurrentVersion}, 检查时间: {time}",
                UpdateStatus.Ignored => $"已忽略版本: {item.Name} {tag}, 检查时间: {time}",
                UpdateStatus.AheadOfLatest => $"当前版本高于最新发布: {item.Name} {item.CurrentVersion} > {tag}, 检查时间: {time}",
                _ => $"检查完成: {item.Name} {tag}, 检查时间: {time}",
            };

        RefreshSummary();
    }

    private void UpdateStatusAfterBatch()
    {
        RefreshSummary();

        var time = DateTimeOffset.Now.ToString("HH:mm");
        var updated = Projects.Where(p => p.Status == UpdateStatus.UpdateAvailable).ToList();
        var errors = Projects.Where(p => p.Status == UpdateStatus.Error).ToList();

        if (updated.Count > 0)
        {
            var stable = updated.Where(p => !p.IsPrerelease).ToList();
            var prereleases = updated.Where(p => p.IsPrerelease).ToList();
            var parts = new List<string>();
            if (stable.Count > 0)
                parts.Add($"发现新版本: {string.Join("、", stable.Select(p => $"{p.Name} {p.LatestRelease?.TagName}".Trim()))}");
            if (prereleases.Count > 0)
                parts.Add($"发现预发布版本: {string.Join("、", prereleases.Select(p => $"{p.Name} {p.LatestRelease?.TagName}".Trim()))}");
            StatusText = $"{string.Join("；", parts)}, 检查时间: {time}";
        }
        else if (errors.Count > 0)
        {
            StatusText = $"检查完成，{errors.Count} 个项目失败（{errors[0].Name}: {errors[0].ErrorMessage}）, 检查时间: {time}";
        }
        else
        {
            var ignored = Projects.Count(p => p.Status == UpdateStatus.Ignored);
        var noVersion = Projects.Count(p => p.Status == UpdateStatus.Unknown);
            var ahead = Projects.Count(p => p.Status == UpdateStatus.AheadOfLatest);
            StatusText = noVersion == 0 && ahead == 0 && ignored == 0
                ? $"全部已是最新版本, 检查时间: {time}"
                : $"检查完成: 共 {Projects.Count} 个项目（{noVersion} 个未设置当前版本，{ahead} 个版本高于最新发布，{ignored} 个已忽略版本）, 检查时间: {time}";
        }
    }

    // ── 属性联动通知 ──────────────────────────────────────────────

    partial void OnSelectedProjectChanged(ProjectItemViewModel? value)
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(IsEmptyState));
        OnPropertyChanged(nameof(HasSelectionVisibility));
        OnPropertyChanged(nameof(IsEmptyStateVisibility));
        OnPropertyChanged(nameof(EmptyStateTitle));
        OnPropertyChanged(nameof(EmptyStateDescription));
        OnPropertyChanged(nameof(CanEditSelected));
        OnPropertyChanged(nameof(CanCheckSelected));

        if (value is not null)
        {
            if (value.IsTranslating)
            {
                ShowTranslationStatus(value, $"正在使用 {Settings.AiModel.Trim()} 翻译「{value.Name}」的更新说明（流式）...");
            }
            else if (_translationStatusItem is not null && !ReferenceEquals(_translationStatusItem, value))
            {
                // 离开正在翻译的项目时，立即清掉它遗留在状态栏里的进度文字
                SetStatus($"已切换到「{value.Name}」");
            }
            _ = TryLoadCachedTranslationAsync(value);
        }
    }

    partial void OnIsCheckingAllChanged(bool value)
    {
        OnPropertyChanged(nameof(IsCheckingAllVisibility));
        OnPropertyChanged(nameof(CanCheck));
        OnPropertyChanged(nameof(CanEditSelected));
        OnPropertyChanged(nameof(CanCheckSelected));
    }
}
