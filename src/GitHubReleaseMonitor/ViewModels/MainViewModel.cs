using System.Collections.ObjectModel;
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
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    public ObservableCollection<ProjectItemViewModel> Projects { get; } = new();

    public AppSettings Settings { get; private set; } = new();

    [ObservableProperty] private ProjectItemViewModel? _selectedProject;
    [ObservableProperty] private bool _isCheckingAll;
    [ObservableProperty] private string _statusText = "就绪";
    [ObservableProperty] private string _summaryText = "0 个项目";

    public MainViewModel()
        : this(new GitHubService(), new ProjectStore(), new SettingsStore())
    {
    }

    public MainViewModel(GitHubService github, ProjectStore projectStore, SettingsStore settingsStore)
    {
        _github = github;
        _projectStore = projectStore;
        _settingsStore = settingsStore;
    }

    // ── 绑定到工具栏 / 空状态显隐的布尔属性 ───────────────────────

    public bool HasSelection => SelectedProject is not null;

    public bool IsEmptyState => SelectedProject is null;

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

        var configs = await _projectStore.LoadAsync();
        Projects.Clear();
        foreach (var config in configs)
            Projects.Add(new ProjectItemViewModel(config));

        SelectedProject = Projects.FirstOrDefault();
        RefreshSummary();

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

    public void ApplySettings(AppSettings settings) => Settings = settings;

    /// <summary>AI 模型是否已启用且配置完整。</summary>
    public bool IsAiConfigured =>
        Settings.AiEnabled &&
        AiTranslationService.IsValidEndpoint(Settings.AiBaseUrl) &&
        !string.IsNullOrWhiteSpace(Settings.AiModel);

    /// <summary>使用已配置的 AI 模型翻译指定项目的更新说明（运行时缓存，结果写回 item）。</summary>
    public async Task TranslateAsync(ProjectItemViewModel item)
    {
        if (item.IsTranslating) return;
        if (!item.HasOriginalBody)
        {
            SetStatus($"{item.Name} 暂无可翻译的更新说明");
            return;
        }

        item.TranslationError = null;
        item.IsTranslating = true;
        var model = Settings.AiModel.Trim();
        SetStatus($"正在使用 {model} 翻译「{item.Name}」的更新说明...");

        try
        {
            var progress = new Progress<string>(message => SetStatus(message));
            var translated = await _translator.TranslateAsync(
                item.OriginalBodyMarkdown, Settings.Clone(), progress, CancellationToken.None);
            item.ApplyTranslation(translated);
            SetStatus($"AI 翻译完成: {item.Name}（模型 {model}）");
        }
        catch (Exception ex)
        {
            item.FailTranslation(ex.Message);
            SetStatus($"AI 翻译失败: {ex.Message}");
        }
        finally
        {
            item.IsTranslating = false;
        }
    }

    public void SetStatus(string text) => StatusText = text;

    public void RefreshSummary()
    {
        if (Projects.Count == 0)
        {
            SummaryText = "0 个项目";
            return;
        }

        var updates = Projects.Count(p => p.Status == UpdateStatus.UpdateAvailable);
        var errors = Projects.Count(p => p.Status == UpdateStatus.Error);
        var text = $"共 {Projects.Count} 个项目";
        if (updates > 0) text += $" · {updates} 个有新版本";
        if (errors > 0) text += $" · {errors} 个项目检查失败";
        SummaryText = text;
    }

    // ── 项目增删与持久化 ──────────────────────────────────────────

    public ProjectItemViewModel AddProject(ProjectConfig config)
    {
        var item = new ProjectItemViewModel(config);
        Projects.Add(item);
        SelectedProject = item;
        RefreshSummary();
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
                ct);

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
                item.Config.ETag = result.ETag;
            }
            else
            {
                // 304：沿用本地缓存，只需重新比较版本
                item.RecalculateStatus();
            }

            item.LastCheckedAt = DateTimeOffset.Now;
        }
        finally
        {
            item.IsChecking = false;
        }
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
            var noVersion = Projects.Count(p => p.Status == UpdateStatus.Unknown);
            var ahead = Projects.Count(p => p.Status == UpdateStatus.AheadOfLatest);
            StatusText = noVersion == 0 && ahead == 0
                ? $"全部已是最新版本, 检查时间: {time}"
                : $"检查完成: 共 {Projects.Count} 个项目（{noVersion} 个未设置当前版本，{ahead} 个版本高于最新发布）, 检查时间: {time}";
        }
    }

    // ── 属性联动通知 ──────────────────────────────────────────────

    partial void OnSelectedProjectChanged(ProjectItemViewModel? value)
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(IsEmptyState));
        OnPropertyChanged(nameof(HasSelectionVisibility));
        OnPropertyChanged(nameof(IsEmptyStateVisibility));
        OnPropertyChanged(nameof(CanEditSelected));
        OnPropertyChanged(nameof(CanCheckSelected));
    }

    partial void OnIsCheckingAllChanged(bool value)
    {
        OnPropertyChanged(nameof(IsCheckingAllVisibility));
        OnPropertyChanged(nameof(CanCheck));
        OnPropertyChanged(nameof(CanEditSelected));
        OnPropertyChanged(nameof(CanCheckSelected));
    }
}
