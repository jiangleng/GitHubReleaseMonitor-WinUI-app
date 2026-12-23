using System.Diagnostics;
using System.Runtime.InteropServices;
using GitHubReleaseMonitor.Dialogs;
using GitHubReleaseMonitor.Models;
using GitHubReleaseMonitor.Services;
using GitHubReleaseMonitor.ViewModels;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.System;

namespace GitHubReleaseMonitor;

public sealed partial class MainWindow : Window
{
    public MainViewModel ViewModel { get; }

    private readonly GitHubService _githubService = new();
    private readonly ProjectStore _projectStore = new();
    private readonly SettingsStore _settingsStore = new();
    private readonly LocalSoftwareScanner _scanner;
    private readonly AssetDownloader _downloader = new();
    private readonly Dictionary<ReleaseAsset, CancellationTokenSource> _downloadCancellations = new();
    private readonly DispatcherTimer _autoCheckTimer = new() { Interval = TimeSpan.FromMinutes(1) };

    private bool _isLoaded;
    private bool _dialogOpen;
    private bool _isScanning;
    private DateTimeOffset _lastAutoCheck = DateTimeOffset.MinValue;

    public MainWindow()
    {
        ViewModel = new MainViewModel(_githubService, _projectStore, _settingsStore);
        _scanner = new LocalSoftwareScanner(_githubService);
        InitializeComponent();

        _autoCheckTimer.Tick += OnAutoCheckTimerTick;
        RootGrid.Loaded += OnRootLoaded;
        Closed += (_, _) => CancelAllDownloads();
    }

    // ── 启动 ─────────────────────────────────────────────────────

    private async void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        if (_isLoaded) return;
        _isLoaded = true;

        ResizeToDefault();

        await ViewModel.InitializeAsync();
        RestartAutoCheckTimer();
    }

    private void ResizeToDefault()
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var dpi = GetDpiForWindow(hwnd);
            var scale = dpi > 0 ? dpi / 96.0 : 1.0;

            var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var work = display.WorkArea;

            // 原 WPF 版默认大约 1200 × 800 逻辑像素
            var width = (int)(1200 * scale);
            var height = (int)(800 * scale);

            // 屏幕较小（或高缩放）时限制在工作区内并居中，避免窗口超出屏幕
            width = Math.Min(width, (int)(work.Width * 0.94));
            height = Math.Min(height, (int)(work.Height * 0.94));

            AppWindow.MoveAndResize(new RectInt32(
                work.X + (work.Width - width) / 2,
                work.Y + (work.Height - height) / 2,
                width,
                height));
        }
        catch
        {
            // 忽略窗口尺寸设置失败
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    // ── 自动检查定时器 ───────────────────────────────────────────

    private void RestartAutoCheckTimer()
    {
        _autoCheckTimer.Stop();
        _lastAutoCheck = DateTimeOffset.Now;

        if (ViewModel.Settings.AutoCheckIntervalMinutes > 0)
            _autoCheckTimer.Start();
    }

    private async void OnAutoCheckTimerTick(object? sender, object e)
    {
        var minutes = ViewModel.Settings.AutoCheckIntervalMinutes;
        if (minutes <= 0 || ViewModel.IsCheckingAll || ViewModel.Projects.Count == 0) return;
        if (DateTimeOffset.Now - _lastAutoCheck < TimeSpan.FromMinutes(minutes)) return;

        _lastAutoCheck = DateTimeOffset.Now;
        await ViewModel.CheckAllAsync();
    }

    // ── 工具栏 / 菜单处理 ─────────────────────────────────────────

    private async void OnCheckAllClick(object sender, RoutedEventArgs e) => await ViewModel.CheckAllAsync();

    private async void OnCheckSelectedClick(object sender, RoutedEventArgs e) => await ViewModel.CheckSelectedAsync();

    private async void OnAddProjectClick(object sender, RoutedEventArgs e) => await AddProjectAsync();

    private async void OnEditSelectedClick(object sender, RoutedEventArgs e) => await EditSelectedAsync();

    private async void OnDeleteSelectedClick(object sender, RoutedEventArgs e) => await DeleteSelectedAsync();

    private async void OnScanLocalClick(object sender, RoutedEventArgs e) => await ScanLocalSoftwareAsync();

    private async void OnUpdateToLatestClick(object sender, RoutedEventArgs e) => await UpdateSelectedToLatestAsync();

    private async void OnSettingsClick(object sender, RoutedEventArgs e) => await OpenSettingsAsync();

    private async void OnAiSettingsClick(object sender, RoutedEventArgs e) => await OpenAiSettingsAsync();

    private async void OnTranslateClick(object sender, RoutedEventArgs e) => await TranslateSelectedAsync();

    private void OnToggleTranslationClick(object sender, RoutedEventArgs e)
    {
        var item = ViewModel.SelectedProject;
        if (item is { HasTranslation: true })
            item.ShowTranslation = !item.ShowTranslation;
    }

    private void OnCopyAllLinksClick(object sender, RoutedEventArgs e) => CopyAllLinks();

    /// <summary>
    /// 一键把选中项目的「当前版本」提升为最新 Release 的 Tag，并落盘。
    /// 相当于用户确认“我已经升级到这个版本”，不会下载或安装任何文件。
    /// </summary>
    private async Task UpdateSelectedToLatestAsync()
    {
        var item = ViewModel.SelectedProject;
        if (item?.LatestRelease is not { } release || string.IsNullOrWhiteSpace(release.TagName)) return;
        if (ViewModel.IsCheckingAll) return;

        var dialog = new ContentDialog
        {
            Title = "更新当前版本",
            Content = $"将「{item.Name}」的当前版本从 {item.CurrentVersionDisplay} 更新为 {release.TagName}？\n\n" +
                      "此操作只更新本工具记录的“当前版本”（确认你已升级到该版本），不会下载或安装任何文件。",
            PrimaryButtonText = "更新",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
        if (!item.ApplyLatestVersion()) return;

        await ViewModel.SaveProjectsAsync();
        ViewModel.RefreshSummary();
        ViewModel.SetStatus($"已将 {item.Name} 的当前版本更新为 {release.TagName}");
    }

    private void OnExitClick(object sender, RoutedEventArgs e) => Close();

    private void OnOpenLogFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var logDir = AppLog.LogDirectory;
            Directory.CreateDirectory(logDir);
            Process.Start(new ProcessStartInfo("explorer.exe", logDir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ViewModel.SetStatus($"无法打开日志目录: {ex.Message}");
            AppLog.Warn($"打开日志目录失败: {ex.Message}");
        }
    }

    private async void OnAboutClick(object sender, RoutedEventArgs e)
    {
        var version = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        var dialog = new ContentDialog
        {
            Title = "关于",
            Content =
                $"GitHub Release 监控工具 v{version}\n\n" +
                "基于 WinUI 3 / Windows App SDK 构建，用于监控指定 GitHub 仓库的最新 Release。\n\n" +
                "数据接口：GitHub REST API。匿名访问每小时限 60 次请求；在“设置”中配置 Personal Access Token 后为 5000 次/小时。",
            CloseButtonText = "确定",
            DefaultButton = ContentDialogButton.Close,
        };
        await ShowDialogAsync(dialog);
    }

    // ── 快捷键 ───────────────────────────────────────────────────

    private async void OnCheckAllShortcutInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await ViewModel.CheckAllAsync();
    }

    private async void OnAddShortcutInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await AddProjectAsync();
    }

    private async void OnEditShortcutInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await EditSelectedAsync();
    }

    private async void OnDeleteShortcutInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await DeleteSelectedAsync();
    }

    // ── 项目增删改 ────────────────────────────────────────────────

    private async Task AddProjectAsync()
    {
        var dialog = new ProjectEditDialog(null, ViewModel.Projects.Select(p => p.RepoFullName));
        await ShowDialogAsync(dialog);
        // 只有校验通过且用户确认时 Result 才非空；不依赖 ShowAsync 的返回值，避免不同 WinUI 版本的行为差异
        if (dialog.Result is null) return;

        var item = ViewModel.AddProject(dialog.BuildConfig());
        await ViewModel.SaveProjectsAsync();
        await ViewModel.CheckSingleAsync(item);
    }

    private async Task EditSelectedAsync()
    {
        var item = ViewModel.SelectedProject;
        if (item is null || ViewModel.IsCheckingAll) return;

        var existing = item.Config;
        var otherRepos = ViewModel.Projects
            .Where(p => !ReferenceEquals(p, item))
            .Select(p => p.RepoFullName);

        var dialog = new ProjectEditDialog(existing, otherRepos);
        await ShowDialogAsync(dialog);
        if (dialog.Result is null) return;

        var updated = dialog.BuildConfig();

        // 仓库或预发布选项变化时丢弃缓存，强制重新拉取；否则保留 ETag/缓存以走 304 路径
        var invalidateCache =
            !string.Equals(updated.RepoFullName, existing.RepoFullName, StringComparison.OrdinalIgnoreCase) ||
            updated.IncludePrerelease != existing.IncludePrerelease;

        if (invalidateCache)
        {
            updated.ETag = null;
            updated.CachedRelease = null;
            updated.LastCheckedAt = null;
        }
        else
        {
            updated.ETag = existing.ETag;
            updated.CachedRelease = existing.CachedRelease;
            updated.LastCheckedAt = existing.LastCheckedAt;
        }

        item.ApplyConfig(updated);
        await ViewModel.SaveProjectsAsync();
        await ViewModel.CheckSingleAsync(item);
    }

    private async Task DeleteSelectedAsync()
    {
        var item = ViewModel.SelectedProject;
        if (item is null || ViewModel.IsCheckingAll) return;

        var dialog = new ContentDialog
        {
            Title = "删除项目",
            Content = $"确定要从监控列表中移除“{item.Name}”吗？\n\n此操作只移除本地监控记录，不会影响 GitHub 上的仓库。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };

        var result = await ShowDialogAsync(dialog);
        if (result != ContentDialogResult.Primary) return;

        ViewModel.RemoveProject(item);
        await ViewModel.SaveProjectsAsync();
    }

    private async Task OpenSettingsAsync()
    {
        var dialog = new SettingsDialog(ViewModel.Settings);
        var result = await ShowDialogAsync(dialog);
        if (result != ContentDialogResult.Primary || dialog.Result is null) return;

        ViewModel.ApplySettings(dialog.Result);
        await ViewModel.SaveSettingsAsync();
        RestartAutoCheckTimer();

        var interval = dialog.Result.AutoCheckIntervalMinutes;
        ViewModel.SetStatus(interval > 0
            ? $"设置已保存，每 {interval} 分钟自动检查一次"
            : "设置已保存，已关闭自动检查");
    }

    // ── AI 模型配置与更新说明翻译 ────────────────────────────────

    private async Task OpenAiSettingsAsync()
    {
        var dialog = new AiSettingsDialog(ViewModel.Settings);
        var result = await ShowDialogAsync(dialog);
        if (result != ContentDialogResult.Primary || dialog.Result is null) return;

        ViewModel.ApplySettings(dialog.Result);
        await ViewModel.SaveSettingsAsync();
        AppLog.Info($"AI 配置已保存: 启用={dialog.Result.AiEnabled}, 模型={dialog.Result.AiModel}, BaseUrl={dialog.Result.AiBaseUrl}, 目标语言={AiTranslationService.ResolveTargetLanguage(dialog.Result)}, Key已配置={!string.IsNullOrWhiteSpace(dialog.Result.AiApiKey)}");

        ViewModel.SetStatus(dialog.Result.AiEnabled
            ? $"AI 模型配置已保存：{dialog.Result.AiModel} @ {dialog.Result.AiBaseUrl}"
            : "AI 模型配置已保存（未启用 AI 翻译）");
    }

    private async Task TranslateSelectedAsync()
    {
        var item = ViewModel.SelectedProject;
        if (item is null || item.IsTranslating) return;
        if (!item.HasOriginalBody)
        {
            ViewModel.SetStatus($"{item.Name} 暂无可翻译的更新说明");
            return;
        }

        if (!ViewModel.IsAiConfigured)
        {
            ViewModel.SetStatus("尚未配置 AI 模型，请先完成 AI 模型配置");
            await OpenAiSettingsAsync();
            if (!ViewModel.IsAiConfigured) return;
        }

        await ViewModel.TranslateAsync(item);
    }

    // ── 扫描本地软件并导入 ────────────────────────────────────────

    private async Task ScanLocalSoftwareAsync()
    {
        if (_isScanning || _dialogOpen) return;
        _isScanning = true;
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var optionsDialog = new ScanOptionsDialog(hwnd);
            await ShowDialogAsync(optionsDialog);
            if (optionsDialog.Options is null) return;
            var options = optionsDialog.Options;

            var progress = new Progress<string>(message => ViewModel.SetStatus(message));
            ViewModel.SetStatus("正在扫描本地软件...");
            var result = await _scanner.ScanAsync(options, ViewModel.Settings.GitHubToken, progress);

            var existing = ViewModel.Projects
                .Select(p => p.RepoFullName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var candidate in result.Candidates)
            {
                candidate.AlreadyMonitored = existing.Contains(candidate.RepoFullName);
                if (candidate.AlreadyMonitored) candidate.IsSelected = false;
            }

            if (result.Candidates.Count == 0)
            {
                var message = "未发现可导入的 GitHub 开源软件候选。\n\n" +
                              "可尝试：\n" +
                              "· 在“扫描本地软件”中勾选“自定义目录”并添加软件所在目录（例如便携软件的解压目录或本地 Git 仓库）；\n" +
                              "· 对未识别的软件，可在“添加项目”中手动输入 GitHub 仓库。";
                if (result.Warnings.Count > 0)
                    message += "\n\n提示：\n" + string.Join("\n", result.Warnings.Take(4));
                ViewModel.SetStatus("扫描完成：未发现候选项目");
                await ShowMessageAsync("扫描完成", message);
                return;
            }

            var dialog = new ScanResultsDialog(result.Candidates, result.Warnings, options.IncludePrerelease);
            await ShowDialogAsync(dialog);
            var selected = dialog.SelectedCandidates;
            if (selected.Count == 0)
            {
                ViewModel.SetStatus("扫描完成：未导入任何项目");
                return;
            }

            var added = new List<ProjectItemViewModel>();
            var skipped = 0;
            foreach (var candidate in selected)
            {
                if (!existing.Add(candidate.RepoFullName))
                {
                    skipped++;
                    continue;
                }
                var config = new ProjectConfig
                {
                    Id = Guid.NewGuid(),
                    Name = candidate.Name,
                    Owner = candidate.Owner,
                    Repo = candidate.Repo,
                    CurrentVersion = candidate.LocalVersion,
                    IncludePrerelease = dialog.IncludePrerelease,
                };
                added.Add(ViewModel.AddProject(config));
            }

            if (added.Count == 0)
            {
                ViewModel.SetStatus($"扫描完成：选中的 {skipped} 个项目均已在监控列表中");
                await ShowMessageAsync("未导入项目", "选中的仓库都已在监控列表中，未新增任何项目。");
                return;
            }

            await ViewModel.SaveProjectsAsync();
            ViewModel.RefreshSummary();
            ViewModel.SetStatus(skipped > 0
                ? $"已导入 {added.Count} 个项目（跳过 {skipped} 个已存在），正在检查更新..."
                : $"已导入 {added.Count} 个项目，正在检查更新...");
            await ViewModel.CheckItemsAsync(added);
        }
        catch (Exception ex)
        {
            ViewModel.SetStatus("扫描失败");
            await ShowMessageAsync("扫描失败", $"扫描本地软件时出错：{ex.Message}");
        }
        finally
        {
            _isScanning = false;
        }
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "确定",
            DefaultButton = ContentDialogButton.Close,
        };
        await ShowDialogAsync(dialog);
    }

    // ── 复制与打开链接 ────────────────────────────────────────────

    /// <summary>复制当前选中项目的全部下载链接（每行一个）。</summary>
    private void CopyAllLinks()
    {
        var item = ViewModel.SelectedProject;
        if (item is null) return;

        var links = item.Assets
            .Select(a => a.BrowserDownloadUrl)
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .ToList();

        if (links.Count == 0)
        {
            ViewModel.SetStatus($"{item.Name} 暂无可复制的下载链接（尚未获取到 Release 或该 Release 没有附件）");
            return;
        }

        CopyToClipboard(string.Join(Environment.NewLine, links));
        ViewModel.SetStatus($"已复制 {links.Count} 个下载链接到剪贴板");
    }

    private void OnCopyAssetClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ReleaseAsset asset } &&
            !string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl))
        {
            CopyToClipboard(asset.BrowserDownloadUrl);
            ViewModel.SetStatus($"已复制下载链接: {asset.Name}");
        }
    }

    // ── 附件下载 ─────────────────────────────────────────────────

    private async void OnDownloadAssetClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ReleaseAsset asset }) return;
        var item = ViewModel.SelectedProject;
        if (item?.LatestRelease is not { } release) return;
        if (string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl) || asset.IsDownloading) return;
        if (_downloadCancellations.ContainsKey(asset)) return;

        var cts = new CancellationTokenSource();
        _downloadCancellations[asset] = cts;
        asset.BeginDownload();
        ViewModel.SetStatus($"正在下载 {asset.Name} ...");

        var progress = new Progress<DownloadProgress>(p =>
        {
            if (!_downloadCancellations.ContainsKey(asset)) return;
            asset.ReportDownloadProgress(p.Percent);
            var percent = p.Percent is { } v ? $" {v:0}%" : "";
            ViewModel.SetStatus($"正在下载 {asset.Name}{percent}");
        });

        try
        {
            var result = await _downloader.DownloadAsync(
                asset.BrowserDownloadUrl,
                item.Config.Owner,
                item.Config.Repo,
                release.TagName,
                asset.Name,
                ViewModel.Settings.GitHubToken,
                progress,
                cts.Token);

            if (result.FilePath is not null)
            {
                asset.CompleteDownload(result.FilePath);
                ViewModel.SetStatus($"下载完成: {result.FilePath}");
            }
            else if (result.Canceled)
            {
                asset.CancelDownload();
                ViewModel.SetStatus($"已取消下载: {asset.Name}");
            }
            else
            {
                asset.CancelDownload();
                ViewModel.SetStatus($"下载失败: {asset.Name} - {result.Error}");
                await ShowMessageAsync("下载失败", $"下载 {asset.Name} 失败：{result.Error}");
            }
        }
        finally
        {
            _downloadCancellations.Remove(asset);
            cts.Dispose();
        }
    }

    private void OnCancelDownloadClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ReleaseAsset asset } &&
            _downloadCancellations.TryGetValue(asset, out var cts))
        {
            cts.Cancel();
            ViewModel.SetStatus($"正在取消下载: {asset.Name}");
        }
    }

    private void OnOpenDownloadFolderClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ReleaseAsset asset } || !asset.HasDownloaded) return;

        try
        {
            if (File.Exists(asset.DownloadedPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{asset.DownloadedPath}\"") { UseShellExecute = true });
                return;
            }

            var folder = Path.GetDirectoryName(asset.DownloadedPath);
            if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
            else
                ViewModel.SetStatus("文件已被移动或删除，无法打开所在位置");
        }
        catch (Exception ex)
        {
            ViewModel.SetStatus($"打开下载位置失败: {ex.Message}");
        }
    }

    private void CancelAllDownloads()
    {
        foreach (var cts in _downloadCancellations.Values.ToList())
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // 忽略取消时的异常
            }
        }
        _downloadCancellations.Clear();
    }

    private void OnOpenReleasePageClick(object sender, RoutedEventArgs e)
    {
        var url = ViewModel.SelectedProject?.HtmlUrl;
        if (!string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url, UriKind.Absolute, out var uri))
            _ = Launcher.LaunchUriAsync(uri);
    }

    private static void CopyToClipboard(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
        Clipboard.Flush();
    }

    // ── 对话框统一入口（避免并发打开多个 ContentDialog 抛出异常）───

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        if (_dialogOpen) return ContentDialogResult.None;

        _dialogOpen = true;
        dialog.XamlRoot = RootGrid.XamlRoot;
        try
        {
            return await dialog.ShowAsync();
        }
        finally
        {
            _dialogOpen = false;
        }
    }
}
