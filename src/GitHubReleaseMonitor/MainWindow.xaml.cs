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
    private SemaphoreSlim _downloadSlots = new(2, 2);
    private int _downloadSlotsCapacity = 2;
    private readonly DispatcherTimer _autoCheckTimer = new() { Interval = TimeSpan.FromMinutes(1) };

    private bool _isLoaded;
    private bool _dialogOpen;
    private bool _isScanning;
    private DateTimeOffset _lastAutoCheck = DateTimeOffset.MinValue;

    // ── 托盘 / 最小化到托盘 / 更新提醒 ───────────────────────────
    private readonly TrayIconService _tray;
    private readonly SubclassProc _subclassDelegate;
    private bool _subclassInstalled;
    private bool _isExiting;
    private bool _trayMinimizeHintShown;
    private bool _balloonIsUpdateNotice;
    private Guid? _notificationTargetProjectId;
    private bool _pendingConfirmRequested;
    private bool _showingUpdateConfirmation;
    private bool _handlingClosePrompt;

    private const uint WmSysCommand = 0x0112;
    private const long ScMinimize = 0xF020;
    private const uint WmSize = 0x0005;
    private const int SizeMinimized = 1;
    private const int SwHide = 0;
    private const int SwShow = 5;
    private const int SwRestore = 9;

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    public MainWindow()
    {
        ViewModel = new MainViewModel(_githubService, _projectStore, _settingsStore);
        _scanner = new LocalSoftwareScanner(_githubService);
        _subclassDelegate = MainWndProc;
        InitializeComponent();

        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        TrySetAppIcon(iconPath);
        _tray = new TrayIconService(iconPath);
        _tray.ShowRequested += RestoreFromTray;
        _tray.CheckRequested += OnTrayCheckRequested;
        _tray.ExitRequested += OnTrayExitRequested;
        _tray.BalloonClicked += OnTrayBalloonClicked;

        _autoCheckTimer.Tick += OnAutoCheckTimerTick;
        AppWindow.Closing += OnAppWindowClosing;
        RootGrid.Loaded += OnRootLoaded;
        Closed += (_, _) =>
        {
            CancelAllDownloads();
            RemoveMinimizeHook();
            _tray.Dispose();
        };
    }

    private void TrySetAppIcon(string iconPath)
    {
        try
        {
            if (!File.Exists(iconPath))
            {
                AppLog.Warn($"应用图标文件不存在: {iconPath}");
                return;
            }
            AppWindow.SetIcon(iconPath);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"设置窗口图标失败: {ex.Message}");
        }
    }

    // ── 启动 ─────────────────────────────────────────────────────

    private async void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        if (_isLoaded) return;
        _isLoaded = true;

        ResizeToDefault();
        InstallMinimizeHook();

        await ViewModel.InitializeAsync();
        ConfigureDownloadSlotsIfIdle();
        RestartAutoCheckTimer();
        AppLog.Info($"自动检查已启动: 间隔={ViewModel.Settings.AutoCheckIntervalMinutes} 分钟, 启动检查={ViewModel.Settings.CheckOnStartup}");

        if (ViewModel.Settings.CheckOnStartup && ViewModel.Projects.Count > 0)
            await NotifyPendingUpdatesAsync();

        if (ViewModel.Settings.StartMinimizedToTray)
        {
            AppLog.Info("按设置启动后最小化到系统托盘");
            DispatcherQueue.TryEnqueue(() => HideToTray());
        }

        await MaybeAutoDownloadRecommendedAssetsAsync();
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
        AppLog.Info($"定时自动检查触发: 项目数={ViewModel.Projects.Count}, 间隔={minutes} 分钟");
        await CheckAllAndNotifyAsync();
    }

    // ── 关闭主窗口（X）行为 / 最小化到托盘 / 托盘菜单 / 更新通知 ──

    private async void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_isExiting) return;

        var action = AppSettings.NormalizeCloseWindowAction(ViewModel.Settings.CloseWindowAction);
        if (action == AppSettings.CloseWindowExit)
        {
            _isExiting = true;
            AppLog.Info("关闭主窗口: 按设置退出程序");
            return;
        }

        if (action == AppSettings.CloseWindowMinimizeToTray)
        {
            args.Cancel = true;
            AppLog.Info("关闭主窗口: 按设置最小化到系统托盘");
            HideToTray();
            return;
        }

        // 首次关闭（或设置为每次询问）：取消本次关闭并弹出选择对话框
        args.Cancel = true;
        if (_handlingClosePrompt || _dialogOpen)
        {
            AppLog.Info("关闭主窗口请求已忽略: 当前有其他对话框正在显示");
            return;
        }

        _handlingClosePrompt = true;
        try
        {
            await PromptCloseActionAsync();
        }
        finally
        {
            _handlingClosePrompt = false;
        }
    }

    private async Task PromptCloseActionAsync()
    {
        AppLog.Info("首次关闭主窗口: 询问最小化到托盘还是退出");
        var dialog = new ContentDialog
        {
            Title = "关闭主窗口",
            Content = new TextBlock
            {
                Text = "请选择点击关闭按钮（X）时的行为。本次选择会被记住，之后可在「设置」中修改。",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 420,
            },
            PrimaryButtonText = "最小化到系统托盘",
            SecondaryButtonText = "退出程序",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };

        var result = await ShowDialogAsync(dialog);
        if (result == ContentDialogResult.Primary)
        {
            ViewModel.Settings.CloseWindowAction = AppSettings.CloseWindowMinimizeToTray;
            await SaveCloseActionAsync();
            AppLog.Info("关闭主窗口行为已保存: 最小化到系统托盘");
            HideToTray();
        }
        else if (result == ContentDialogResult.Secondary)
        {
            ViewModel.Settings.CloseWindowAction = AppSettings.CloseWindowExit;
            await SaveCloseActionAsync();
            AppLog.Info("关闭主窗口行为已保存: 退出程序");
            _isExiting = true;
            Close();
        }
        else
        {
            AppLog.Info("关闭主窗口: 用户取消");
        }
    }

    private async Task SaveCloseActionAsync()
    {
        try
        {
            await ViewModel.SaveSettingsAsync();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"保存关闭窗口行为失败: {ex.Message}");
        }
    }

    private void InstallMinimizeHook()
    {
        if (_subclassInstalled) return;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (hwnd == IntPtr.Zero) return;
        _subclassInstalled = SetWindowSubclass(hwnd, _subclassDelegate, (UIntPtr)1, IntPtr.Zero);
        AppLog.Info($"最小化到托盘钩子安装: ok={_subclassInstalled}");
    }

    private void RemoveMinimizeHook()
    {
        if (!_subclassInstalled) return;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (hwnd != IntPtr.Zero)
            RemoveWindowSubclass(hwnd, _subclassDelegate, (UIntPtr)1);
        _subclassInstalled = false;
    }

    private IntPtr MainWndProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData)
    {
        if (uMsg == WmSysCommand && ((wParam.ToInt64() & 0xFFF0) == ScMinimize))
        {
            HideToTray();
            return IntPtr.Zero;
        }

        if (uMsg == WmSize && ((wParam.ToInt64() & 0xFFFF) == SizeMinimized))
        {
            HideToTray();
            return IntPtr.Zero;
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private void HideToTray()
    {
        if (_isExiting) return;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (hwnd == IntPtr.Zero) return;

        ShowWindow(hwnd, SwHide);
        AppLog.Info("窗口已最小化到系统托盘");

        if (!_trayMinimizeHintShown && _tray.IsAvailable)
        {
            _trayMinimizeHintShown = true;
            _balloonIsUpdateNotice = false;
            _tray.ShowBalloon("GitHub Release 监控工具", "已最小化到系统托盘，双击托盘图标可恢复窗口。");
        }
    }

    /// <summary>当用户再次启动程序时，由单实例监听调用：恢复并前置已有窗口。</summary>
    public void ActivateFromSecondInstance()
    {
        RestoreFromTray();
        AppLog.Info("已从第二次启动恢复主窗口");
    }

    private void RestoreFromTray()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (hwnd == IntPtr.Zero) return;

        if (IsIconic(hwnd))
            ShowWindow(hwnd, SwRestore);
        ShowWindow(hwnd, SwShow);
        try { AppWindow.Show(); } catch { /* ignore */ }
        SetForegroundWindow(hwnd);
        Activate();
        AppLog.Info("从托盘恢复主窗口");
    }

    private void OnTrayExitRequested()
    {
        AppLog.Info("通过托盘菜单退出应用");
        _isExiting = true;
        Close();
    }

    private async void OnTrayCheckRequested()
    {
        if (ViewModel.IsCheckingAll) return;
        await CheckAllAndNotifyAsync();
    }

    private async Task CheckAllAndNotifyAsync()
    {
        await ViewModel.CheckAllAsync();
        await PostCheckAsync();
    }

    /// <summary>检查结束后的统一后处理：更新提醒写入通知中心/托盘气泡，并按需自动下载推荐附件。</summary>
    private async Task PostCheckAsync()
    {
        await NotifyPendingUpdatesAsync();
        await MaybeAutoDownloadRecommendedAssetsAsync();
    }

    private sealed record UpdateNotice(ProjectItemViewModel Item, string Repo, string Tag);

    private List<UpdateNotice> GetUnacknowledgedUpdates()
    {
        var list = new List<UpdateNotice>();
        foreach (var item in ViewModel.Projects)
        {
            if (item.Status != UpdateStatus.UpdateAvailable) continue;
            var tag = item.LatestRelease?.TagName?.Trim() ?? "";
            if (tag.Length == 0) continue;
            var repo = item.Config.RepoFullName;
            if (ViewModel.Settings.IsUpdateAcknowledged(repo, tag)) continue;
            list.Add(new UpdateNotice(item, repo, tag));
        }
        return list;
    }

    /// <summary>自动检查/托盘检查后，对未确认的新版本在右下角弹出托盘通知。返回是否成功弹出了通知。</summary>
    private async Task<bool> NotifyPendingUpdatesAsync()
    {
        // 让当前批次的检查结果与保存先完成（此方法只做 UI 展示，无需额外异步，但保留异步签名便于以后扩展）
        await Task.CompletedTask;

        var pending = GetUnacknowledgedUpdates();
        if (pending.Count == 0)
        {
            AppLog.Info("更新提醒: 没有需要提醒的新版本（无更新或均已确认）");
            return false;
        }

        var historyAdded = 0;
        foreach (var p in pending)
        {
            var added = await ViewModel.AddNotificationAsync(
                NotificationKinds.UpdateAvailable,
                $"发现新版本：{p.Item.Name} {p.Tag}",
                $"当前版本 {p.Item.CurrentVersionDisplay}，最新版本 {p.Tag}。点击“查看项目”可在详情页确认此版本。",
                p.Item.Config.Id,
                dedupKey: $"update:{p.Repo}@{p.Tag}");
            if (added) historyAdded++;
        }

        var shownNames = pending.Take(3).Select(p => $"{p.Item.Name} {p.Tag}").ToList();
        var names = string.Join("、", shownNames);
        if (pending.Count > shownNames.Count)
            names += $" 等 {pending.Count} 个";
        var title = pending.Count == 1 ? "发现新版本" : $"发现 {pending.Count} 个新版本";
        var message = $"{names}\n点击通知查看并确认后，本版本不再提示。";

        var bubbleEnabled = ViewModel.Settings.EnableTrayBalloonAlerts;
        var ok = false;
        if (bubbleEnabled)
        {
            _balloonIsUpdateNotice = true;
            _notificationTargetProjectId = pending[0].Item.Config.Id;
            ok = _tray.ShowBalloon(title, message);
            if (!ok)
            {
                _balloonIsUpdateNotice = false;
                AppLog.Warn("更新提醒托盘气泡弹出失败");
            }
        }
        else
        {
            _balloonIsUpdateNotice = false;
            _notificationTargetProjectId = null;
            AppLog.Info("托盘气泡提醒已关闭，更新提醒仅写入通知中心");
        }

        var noticeHint = ok ? "右下角已提醒" : "已写入通知中心";
        ViewModel.SetStatus(pending.Count == 1
            ? $"发现新版本: {pending[0].Item.Name} {pending[0].Tag}（{noticeHint}，点击通知可确认）"
            : $"发现 {pending.Count} 个新版本（{noticeHint}，点击通知可确认）");
        AppLog.Info($"更新提醒: 待确认={pending.Count}, 新增历史通知={historyAdded}, 气泡={ok}, 气泡开关={bubbleEnabled}, 项目={string.Join("; ", pending.Select(p => $"{p.Repo}@{p.Tag}"))}");
        return ok || historyAdded > 0;
    }

    private async void OnTrayBalloonClicked()
    {
        AppLog.Info($"用户点击托盘通知: 类型={(_balloonIsUpdateNotice ? "更新提醒" : "托盘提示")}");
        RestoreFromTray();
        if (!_balloonIsUpdateNotice) return;
        _balloonIsUpdateNotice = false;
        if (_notificationTargetProjectId is { } targetId)
            ViewModel.SelectProjectById(targetId);
        await TryShowPendingUpdateConfirmationAsync();
    }

    /// <summary>弹出更新确认对话框；用户点击“确认”后记录已确认的仓库+版本，之后同一版本不再提醒。</summary>
    private async Task TryShowPendingUpdateConfirmationAsync()
    {
        if (_showingUpdateConfirmation || _isExiting) return;
        if (_dialogOpen)
        {
            _pendingConfirmRequested = true;
            return;
        }

        var pending = GetUnacknowledgedUpdates();
        if (pending.Count == 0)
        {
            _pendingConfirmRequested = false;
            return;
        }

        _pendingConfirmRequested = false;
        _showingUpdateConfirmation = true;
        try
        {
            var lines = pending.Take(12)
                .Select(p => $"• {p.Item.Name}: {p.Tag}（当前版本 {p.Item.CurrentVersionDisplay}）")
                .ToList();
            if (pending.Count > lines.Count)
                lines.Add($"… 共 {pending.Count} 个");
            var content = "以下项目有新版本：\n\n" + string.Join("\n", lines) +
                          "\n\n点击「确认」后，这些版本的右下角提醒将不再出现；以后发布更新的版本时会再次提醒。";

            var dialog = new ContentDialog
            {
                Title = pending.Count == 1 ? "确认新版本提醒" : $"确认 {pending.Count} 个新版本提醒",
                Content = new TextBlock { Text = content, TextWrapping = TextWrapping.Wrap, MaxWidth = 560 },
                PrimaryButtonText = "确认",
                CloseButtonText = "稍后提醒",
                DefaultButton = ContentDialogButton.Primary,
            };

            var result = await ShowDialogAsync(dialog);
            if (result != ContentDialogResult.Primary)
            {
                AppLog.Info($"更新提醒未确认（稍后提醒）: 待确认={pending.Count}");
                ViewModel.SetStatus($"仍有 {pending.Count} 个新版本未确认，下次自动检查时会再次提醒");
                return;
            }

            foreach (var p in pending)
                ViewModel.Settings.AcknowledgeUpdate(p.Repo, p.Tag);
            await ViewModel.SaveSettingsAsync();
            await ViewModel.MarkUpdateNotificationsReadAsync(pending.Select(p => (p.Repo, p.Tag)));

            AppLog.Info($"更新提醒已确认: {string.Join("; ", pending.Select(p => $"{p.Repo}@{p.Tag}"))}");
            ViewModel.SetStatus(pending.Count == 1
                ? $"已确认 {pending[0].Item.Name} {pending[0].Tag} 的更新提醒，本版本不再提示"
                : $"已确认 {pending.Count} 个项目的更新提醒，本版本不再提示");
        }
        finally
        {
            _showingUpdateConfirmation = false;
        }
    }

    // ── 工具栏 / 菜单处理 ─────────────────────────────────────────

    private async void OnCheckAllClick(object sender, RoutedEventArgs e) => await CheckAllAndNotifyAsync();

    private async void OnCheckSelectedClick(object sender, RoutedEventArgs e)
    {
        await ViewModel.CheckSelectedAsync();
        await PostCheckAsync();
    }

    private async void OnAddProjectClick(object sender, RoutedEventArgs e) => await AddProjectAsync();

    private async void OnEditSelectedClick(object sender, RoutedEventArgs e) => await EditSelectedAsync();

    private async void OnDeleteSelectedClick(object sender, RoutedEventArgs e) => await DeleteSelectedAsync();

    private async void OnScanLocalClick(object sender, RoutedEventArgs e) => await ScanLocalSoftwareAsync();

    private async void OnUpdateToLatestClick(object sender, RoutedEventArgs e) => await UpdateSelectedToLatestAsync();

    private async void OnSettingsClick(object sender, RoutedEventArgs e) => await OpenSettingsAsync();

    private async void OnToggleIgnoreVersionClick(object sender, RoutedEventArgs e)
        => await ViewModel.ToggleSelectedIgnoredVersionAsync();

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
        await CheckAllAndNotifyAsync();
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
        await PostCheckAsync();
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

        // 仓库或预发布选项变化时丢弃 Release 缓存，强制重新拉取；否则保留 ETag/缓存以走 304 路径
        var repoChanged = !string.Equals(updated.RepoFullName, existing.RepoFullName, StringComparison.OrdinalIgnoreCase);
        var invalidateCache = repoChanged || updated.IncludePrerelease != existing.IncludePrerelease;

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

        // 只有仓库变化才丢弃本地安装信息；仅切换“包含预发布”时保留本机版本检测结果
        if (repoChanged)
        {
            updated.LocalSourcePath = null;
            updated.LocalDetectedVersion = null;
            updated.LocalVersionEvidence = null;
            updated.LocalVersionCheckedAt = null;
        }
        else
        {
            updated.LocalSourcePath = existing.LocalSourcePath;
            updated.LocalDetectedVersion = existing.LocalDetectedVersion;
            updated.LocalVersionEvidence = existing.LocalVersionEvidence;
            updated.LocalVersionCheckedAt = existing.LocalVersionCheckedAt;
        }

        item.ApplyConfig(updated);
        await ViewModel.SaveProjectsAsync();
        await ViewModel.CheckSingleAsync(item);
        await PostCheckAsync();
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
        ConfigureDownloadSlotsIfIdle();
        RestartAutoCheckTimer();
        AppLog.Info($"设置已保存: 自动下载推荐附件={dialog.Result.AutoDownloadRecommendedAssets}, 下载后自动打开安装包={dialog.Result.AutoOpenInstallerAfterDownload}, 最大并发下载={dialog.Result.MaxConcurrentDownloads}, 托盘气泡={dialog.Result.EnableTrayBalloonAlerts}, 通知(新版本/下载完成/下载失败/检查失败)={dialog.Result.NotifyOnNewVersion}/{dialog.Result.NotifyOnDownloadCompleted}/{dialog.Result.NotifyOnDownloadFailed}/{dialog.Result.NotifyOnCheckFailed}");

        var startupOk = StartupManager.TryApply(dialog.Result.StartWithWindows, out var startupError);
        var interval = dialog.Result.AutoCheckIntervalMinutes;
        var baseStatus = interval > 0
            ? $"设置已保存，每 {interval} 分钟自动检查一次"
            : "设置已保存，已关闭自动检查";
        ViewModel.SetStatus(startupOk ? baseStatus : $"{baseStatus}；但开机启动项写入失败：{startupError}");
        if (!startupOk)
            await ShowMessageAsync("开机启动设置失败", $"无法更新当前用户启动项：{startupError}");
    }

    // ── 通知中心 ─────────────────────────────────────────────────

    private async void OnNotificationsClick(object sender, RoutedEventArgs e) => await OpenNotificationsAsync();

    private async Task OpenNotificationsAsync()
    {
        if (_dialogOpen) return;
        var dialog = new NotificationsDialog(ViewModel.Notifications.ToList(), ViewModel.UnreadNotificationCount);
        await ShowDialogAsync(dialog);

        if (dialog.SelectedNotificationId is { } notificationId)
        {
            var notification = ViewModel.Notifications.FirstOrDefault(n => n.Id == notificationId);
            if (notification is not null)
                await ViewModel.MarkNotificationReadAsync(notification);
        }

        if (dialog.SelectedProjectId is { } projectId)
        {
            RestoreFromTray();
            ViewModel.SelectProjectById(projectId);
            AppLog.Info($"从通知中心查看项目: projectId={projectId}");
        }

        if (dialog.MarkAllReadRequested)
            await ViewModel.MarkAllNotificationsReadAsync();
        if (dialog.ClearRequested)
            await ViewModel.ClearNotificationsAsync();
    }

    // ── AI 模型配置与更新说明翻译 ────────────────────────────────

    private async Task OpenAiSettingsAsync()
    {
        var dialog = new AiSettingsDialog(ViewModel.Settings, () => ViewModel.ClearTranslationCacheAsync());
        var result = await ShowDialogAsync(dialog);
        if (result != ContentDialogResult.Primary || dialog.Result is null) return;

        ViewModel.ApplySettings(dialog.Result);
        await ViewModel.SaveSettingsAsync();
        AppLog.Info($"AI 配置已保存: 启用={dialog.Result.AiEnabled}, 模型={dialog.Result.AiModel}, BaseUrl={dialog.Result.AiBaseUrl}, 目标语言={AiTranslationService.ResolveTargetLanguage(dialog.Result)}, 并发={dialog.Result.AiMaxConcurrency}, 自定义提示词长度={dialog.Result.AiCustomPrompt.Length}, Key已配置={!string.IsNullOrWhiteSpace(dialog.Result.AiApiKey)}");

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
                    LocalSourcePath = string.IsNullOrWhiteSpace(candidate.SourcePath) ? null : candidate.SourcePath,
                    LocalDetectedVersion = candidate.LocalVersion,
                    LocalVersionEvidence = candidate.Evidence,
                    LocalVersionCheckedAt = DateTimeOffset.Now,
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
            await PostCheckAsync();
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

    // ── 搜索筛选 / 推荐附件 ─────────────────────────────────────

    private void OnClearFiltersClick(object sender, RoutedEventArgs e)
    {
        ViewModel.ClearFilters();
        ViewModel.SetStatus("已清除搜索与筛选条件");
    }

    private async void OnDownloadRecommendedAssetClick(object sender, RoutedEventArgs e)
    {
        var item = ViewModel.SelectedProject;
        if (item?.LatestRelease is not { } release) return;
        var asset = item.RecommendedAsset;
        if (asset is null)
        {
            await ShowMessageAsync("没有推荐附件", "当前 Release 中没有适合 Windows x64 的安装包附件，请在下方附件列表中手动选择。");
            return;
        }
        await StartAssetDownloadAsync(item, release, asset);
    }

    // ── 附件下载 ─────────────────────────────────────────────────

    private async void OnDownloadAssetClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ReleaseAsset asset }) return;
        var item = ViewModel.SelectedProject;
        if (item?.LatestRelease is not { } release) return;
        await StartAssetDownloadAsync(item, release, asset);
    }

    private async Task StartAssetDownloadAsync(ProjectItemViewModel item, ReleaseSnapshot release, ReleaseAsset asset)
    {
        if (string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl)) return;
        if (asset.IsDownloading || asset.IsQueued || _downloadCancellations.ContainsKey(asset)) return;

        var cts = new CancellationTokenSource();
        _downloadCancellations[asset] = cts;
        asset.MarkQueued();
        ViewModel.SetStatus($"已加入下载队列: {asset.Name}（并发上限 {_downloadSlotsCapacity}）");
        AppLog.Info($"下载入队: {item.Name} / {asset.Name}, 并发上限={_downloadSlotsCapacity}, 当前队列/活动={_downloadCancellations.Count}");

        var progress = new Progress<DownloadProgress>(p =>
        {
            if (!_downloadCancellations.ContainsKey(asset) || !asset.IsDownloading) return;
            asset.ReportDownloadProgress(p.Percent);
            var percent = p.Percent is { } v ? $" {v:0}%" : "";
            ViewModel.SetStatus($"正在下载 {asset.Name}{percent}");
        });

        var enteredSlot = false;
        try
        {
            await _downloadSlots.WaitAsync(cts.Token);
            enteredSlot = true;
            cts.Token.ThrowIfCancellationRequested();

            asset.BeginDownload();
            ViewModel.SetStatus($"正在下载 {asset.Name} ...");

            var result = await _downloader.DownloadAsync(
                asset.BrowserDownloadUrl,
                item.Config.Owner,
                item.Config.Repo,
                release.TagName,
                asset.Name,
                ViewModel.Settings.GitHubToken,
                progress,
                cts.Token,
                expectedSha256: asset.Digest);

            if (result.FilePath is not null)
            {
                asset.CompleteDownload(result.FilePath);
                ViewModel.SetStatus($"下载完成: {result.FilePath}");
                AppLog.Info($"附件下载完成: {item.Name} / {asset.Name}, 文件={result.FilePath}, 安装包={asset.IsInstallerFile}");

                await ViewModel.AddNotificationAsync(
                    NotificationKinds.DownloadCompleted,
                    $"下载完成：{item.Name}",
                    $"{asset.Name} 已保存到：{result.FilePath}",
                    item.Config.Id);

                if (ViewModel.Settings.AutoOpenInstallerAfterDownload && asset.IsInstallerFile)
                {
                    var launched = await LaunchInstallerAsync(asset, showErrorDialog: false);
                    if (!launched)
                    {
                        await ViewModel.AddNotificationAsync(
                            NotificationKinds.Info,
                            $"无法自动打开安装包：{item.Name}",
                            $"{asset.Name} 已下载，但自动启动安装包失败，请在详情页手动点击“打开安装包”。",
                            item.Config.Id);
                    }
                }
            }
            else if (result.Canceled)
            {
                asset.CancelDownload();
                ViewModel.SetStatus($"已取消下载: {asset.Name}");
                AppLog.Info($"附件下载已取消: {item.Name} / {asset.Name}");
            }
            else
            {
                asset.CancelDownload();
                ViewModel.SetStatus($"下载失败: {asset.Name} - {result.Error}");
                AppLog.Warn($"附件下载失败: {item.Name} / {asset.Name}, error={result.Error}");
                await ViewModel.AddNotificationAsync(
                    NotificationKinds.DownloadFailed,
                    $"下载失败：{item.Name}",
                    $"{asset.Name}：{result.Error}",
                    item.Config.Id);
                await ShowMessageAsync("下载失败", $"下载 {asset.Name} 失败：{result.Error}");
            }
        }
        catch (OperationCanceledException)
        {
            asset.CancelDownload();
            ViewModel.SetStatus($"已取消下载: {asset.Name}");
            AppLog.Info($"附件下载已取消（含排队中取消）: {item.Name} / {asset.Name}");
        }
        catch (Exception ex)
        {
            asset.CancelDownload();
            ViewModel.SetStatus($"下载失败: {asset.Name} - {ex.Message}");
            AppLog.Error("附件下载异常", ex);
            await ViewModel.AddNotificationAsync(
                NotificationKinds.DownloadFailed,
                $"下载失败：{item.Name}",
                $"{asset.Name}：{ex.Message}",
                item.Config.Id);
            await ShowMessageAsync("下载失败", $"下载 {asset.Name} 失败：{ex.Message}");
        }
        finally
        {
            if (enteredSlot)
                _downloadSlots.Release();
            _downloadCancellations.Remove(asset);
            cts.Dispose();
            ConfigureDownloadSlotsIfIdle();
        }
    }

    /// <summary>更新下载并发数设置；仅在当前没有下载/排队任务时重新创建信号量。</summary>
    private void ConfigureDownloadSlotsIfIdle()
    {
        if (_downloadCancellations.Count > 0) return;

        var desired = Math.Clamp(ViewModel.Settings.MaxConcurrentDownloads <= 0 ? 2 : ViewModel.Settings.MaxConcurrentDownloads, 1, 5);
        if (desired == _downloadSlotsCapacity) return;

        try
        {
            _downloadSlots.Dispose();
        }
        catch { /* ignore */ }
        _downloadSlots = new SemaphoreSlim(desired, desired);
        _downloadSlotsCapacity = desired;
        AppLog.Info($"下载并发数已应用: {desired}");
    }

    /// <summary>按设置自动下载所有待更新项目的推荐 Windows 安装包（受并发上限约束）。</summary>
    private async Task MaybeAutoDownloadRecommendedAssetsAsync()
    {
        if (!ViewModel.Settings.AutoDownloadRecommendedAssets) return;

        var targets = ViewModel.Projects
            .Where(p => p.Status == UpdateStatus.UpdateAvailable &&
                        p.LatestRelease is not null &&
                        p.RecommendedAsset is { CanDownload: true, HasDownloaded: false })
            .Select(p => (Item: p, Release: p.LatestRelease!, Asset: p.RecommendedAsset!))
            .ToList();
        if (targets.Count == 0) return;

        AppLog.Info($"自动下载推荐附件: 项目数={targets.Count}, 并发上限={_downloadSlotsCapacity}");
        try
        {
            await Task.WhenAll(targets.Select(t => StartAssetDownloadAsync(t.Item, t.Release, t.Asset)));
        }
        catch (Exception ex)
        {
            AppLog.Error("自动下载推荐附件失败", ex);
        }
    }

    private async void OnOpenInstallerClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ReleaseAsset asset }) return;
        await LaunchInstallerAsync(asset, showErrorDialog: true);
    }

    /// <summary>启动已下载的安装包（.exe/.msi/.msix）。成功返回 true。</summary>
    private async Task<bool> LaunchInstallerAsync(ReleaseAsset asset, bool showErrorDialog)
    {
        if (!asset.HasDownloaded || string.IsNullOrWhiteSpace(asset.DownloadedPath))
        {
            if (showErrorDialog)
                await ShowMessageAsync("无法打开安装包", $"{asset.Name} 尚未下载完成，请先下载。");
            return false;
        }

        if (!asset.IsInstallerFile)
        {
            if (showErrorDialog)
                await ShowMessageAsync("无法自动打开", $"{asset.Name} 不是可运行的安装包（.exe/.msi/.msix）。\n\n请点击“打开位置”后手动解压或运行。");
            return false;
        }

        var path = asset.DownloadedPath;
        if (!File.Exists(path))
        {
            ViewModel.SetStatus($"安装包文件不存在: {asset.Name}");
            if (showErrorDialog)
                await ShowMessageAsync("无法打开安装包", $"文件不存在或已被移动：\n{path}");
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            ViewModel.SetStatus($"正在打开安装包: {asset.Name}");
            AppLog.Info($"打开安装包: {path}");
            return true;
        }
        catch (Exception ex)
        {
            ViewModel.SetStatus($"打开安装包失败: {asset.Name} - {ex.Message}");
            AppLog.Error($"打开安装包失败: {path}", ex);
            if (showErrorDialog)
                await ShowMessageAsync("打开安装包失败", $"无法运行 {asset.Name}：{ex.Message}");
            return false;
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

    private async void OnRescanLocalVersionClick(object sender, RoutedEventArgs e)
    {
        var item = ViewModel.SelectedProject;
        if (item is null) return;
        await ViewModel.RescanLocalVersionAsync(item);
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
            if (_pendingConfirmRequested && !_isExiting && !_showingUpdateConfirmation)
            {
                _pendingConfirmRequested = false;
                DispatcherQueue.TryEnqueue(() => _ = TryShowPendingUpdateConfirmationAsync());
            }
        }
    }
}
