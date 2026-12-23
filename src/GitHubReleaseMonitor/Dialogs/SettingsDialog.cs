using GitHubReleaseMonitor.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace GitHubReleaseMonitor.Dialogs;

/// <summary>设置对话框：API Token、自动检查间隔、启动时检查。</summary>
public sealed class SettingsDialog : ContentDialog
{
    private static readonly SolidColorBrush HintBrush = new(Color.FromArgb(255, 96, 94, 92));

    private readonly TextBox _tokenBox;
    private readonly TextBox _apiBaseBox;
    private readonly ToggleSwitch _windowsStartupSwitch;
    private readonly ToggleSwitch _startMinimizedSwitch;
    private readonly NumberBox _intervalBox;
    private readonly ToggleSwitch _startupSwitch;
    private readonly ToggleSwitch _syncLocalSwitch;
    private readonly ComboBox _closeActionBox;
    private readonly ToggleSwitch _autoDownloadSwitch;
    private readonly ToggleSwitch _autoOpenInstallerSwitch;
    private readonly NumberBox _maxDownloadsBox;
    private readonly ToggleSwitch _balloonSwitch;
    private readonly ToggleSwitch _notifyNewVersionSwitch;
    private readonly ToggleSwitch _notifyDownloadCompletedSwitch;
    private readonly ToggleSwitch _notifyDownloadFailedSwitch;
    private readonly ToggleSwitch _notifyCheckFailedSwitch;
    private readonly AppSettings _source;

    public AppSettings? Result { get; private set; }

    public SettingsDialog(AppSettings current)
    {
        _source = current;
        Title = "设置";
        PrimaryButtonText = "保存";
        CloseButtonText = "取消";
        DefaultButton = ContentDialogButton.Secondary;
        MinWidth = 460;

        _tokenBox = new TextBox
        {
            PlaceholderText = "可选：GitHub Personal Access Token",
            Text = current.GitHubToken,
            AcceptsReturn = false,
        };

        _apiBaseBox = new TextBox
        {
            PlaceholderText = "https://api.github.com",
            Text = string.IsNullOrWhiteSpace(current.GitHubApiBaseUrl) ? "https://api.github.com" : current.GitHubApiBaseUrl,
            AcceptsReturn = false,
        };

        _windowsStartupSwitch = new ToggleSwitch
        {
            Header = "登录 Windows 后自动启动",
            OnContent = "开",
            OffContent = "关",
            IsOn = current.StartWithWindows,
        };

        _startMinimizedSwitch = new ToggleSwitch
        {
            Header = "启动后最小化到系统托盘",
            OnContent = "开",
            OffContent = "关",
            IsOn = current.StartMinimizedToTray,
        };

        _intervalBox = new NumberBox
        {
            Minimum = 0,
            Maximum = 1440,
            SmallChange = 5,
            LargeChange = 30,
            Value = current.AutoCheckIntervalMinutes,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };

        _startupSwitch = new ToggleSwitch
        {
            Header = "启动时自动检查更新",
            OnContent = "开",
            OffContent = "关",
            IsOn = current.CheckOnStartup,
        };

        _syncLocalSwitch = new ToggleSwitch
        {
            Header = "检查时同步本机已安装版本",
            OnContent = "开",
            OffContent = "关",
            IsOn = current.SyncLocalVersionsOnCheck,
        };

        _closeActionBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        _closeActionBox.Items.Add(new ComboBoxItem { Content = "每次关闭时询问", Tag = AppSettings.CloseWindowAsk });
        _closeActionBox.Items.Add(new ComboBoxItem { Content = "最小化到系统托盘", Tag = AppSettings.CloseWindowMinimizeToTray });
        _closeActionBox.Items.Add(new ComboBoxItem { Content = "直接退出程序", Tag = AppSettings.CloseWindowExit });
        var closeAction = AppSettings.NormalizeCloseWindowAction(current.CloseWindowAction);
        _closeActionBox.SelectedIndex = closeAction switch
        {
            AppSettings.CloseWindowMinimizeToTray => 1,
            AppSettings.CloseWindowExit => 2,
            _ => 0,
        };

        _autoDownloadSwitch = new ToggleSwitch
        {
            Header = "发现新版本后自动下载推荐附件",
            OnContent = "开",
            OffContent = "关",
            IsOn = current.AutoDownloadRecommendedAssets,
        };

        _autoOpenInstallerSwitch = new ToggleSwitch
        {
            Header = "安装包下载完成后自动打开",
            OnContent = "开",
            OffContent = "关",
            IsOn = current.AutoOpenInstallerAfterDownload,
        };

        _maxDownloadsBox = new NumberBox
        {
            Minimum = 1,
            Maximum = 5,
            SmallChange = 1,
            LargeChange = 1,
            Value = Math.Clamp(current.MaxConcurrentDownloads <= 0 ? 2 : current.MaxConcurrentDownloads, 1, 5),
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };

        _balloonSwitch = new ToggleSwitch
        {
            Header = "发现新版本时显示系统托盘气泡提醒",
            OnContent = "开",
            OffContent = "关",
            IsOn = current.EnableTrayBalloonAlerts,
        };

        _notifyNewVersionSwitch = new ToggleSwitch
        {
            Header = "发现新版本写入通知中心",
            OnContent = "开",
            OffContent = "关",
            IsOn = current.NotifyOnNewVersion,
        };

        _notifyDownloadCompletedSwitch = new ToggleSwitch
        {
            Header = "下载完成写入通知中心",
            OnContent = "开",
            OffContent = "关",
            IsOn = current.NotifyOnDownloadCompleted,
        };

        _notifyDownloadFailedSwitch = new ToggleSwitch
        {
            Header = "下载失败写入通知中心",
            OnContent = "开",
            OffContent = "关",
            IsOn = current.NotifyOnDownloadFailed,
        };

        _notifyCheckFailedSwitch = new ToggleSwitch
        {
            Header = "项目检查失败写入通知中心",
            OnContent = "开",
            OffContent = "关",
            IsOn = current.NotifyOnCheckFailed,
        };

        var panel = new StackPanel { Spacing = 12, MinWidth = 420 };

        panel.Children.Add(Labeled(label: "GitHub Token", child: _tokenBox));
        panel.Children.Add(new TextBlock
        {
            Text = "Token 只需 public_repo 读权限（经典 Token 可勾选 repo 下的 public_repo；Fine-grained Token 给 Public repositories 只读即可）。匿名访问每小时仅 60 次请求；配置 Token 后为 5000 次/小时。",
            FontSize = 11,
            Foreground = HintBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        panel.Children.Add(Labeled(label: "GitHub API 地址（默认 https://api.github.com，可填镜像/反向代理）", child: _apiBaseBox));
        panel.Children.Add(Labeled(label: "自动检查间隔（分钟，0 = 关闭自动检查；默认 60 即每小时）", child: _intervalBox));
        panel.Children.Add(_startupSwitch);
        panel.Children.Add(_windowsStartupSwitch);
        panel.Children.Add(_startMinimizedSwitch);
        panel.Children.Add(new TextBlock
        {
            Text = "“登录 Windows 后自动启动”写入当前用户启动项；配合托盘最小化可实现开机静默检查。",
            FontSize = 11,
            Foreground = HintBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        panel.Children.Add(_syncLocalSwitch);
        panel.Children.Add(new TextBlock
        {
            Text = "开启后，每次检查前先识别本机已安装软件的版本；发现本机已升级时自动同步“当前版本”，仅升级不降级。扫描结果缓存 10 分钟，详情页可随时“重新扫描本地版本”。",
            FontSize = 11,
            Foreground = HintBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        panel.Children.Add(Labeled(label: "关闭主窗口（X）时", child: _closeActionBox));
        panel.Children.Add(new TextBlock
        {
            Text = "首次点击关闭按钮时会询问一次「最小化到系统托盘」或「退出程序」，并记住选择；之后可在此处随时修改。",
            FontSize = 11,
            Foreground = HintBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        panel.Children.Add(SectionTitle("下载与安装包"));
        panel.Children.Add(_autoDownloadSwitch);
        panel.Children.Add(_autoOpenInstallerSwitch);
        panel.Children.Add(Labeled(label: "最大同时下载数（1–5，其余下载排队等待）", child: _maxDownloadsBox));
        panel.Children.Add(new TextBlock
        {
            Text = "推荐附件优先选择 Windows 安装包（.exe/.msi/.msix）；下载支持进度显示、排队与取消。安装包下载完成后可在附件行点击「打开安装包」一键运行，自动打开仅对 .exe/.msi/.msix 等安装包生效。",
            FontSize = 11,
            Foreground = HintBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        panel.Children.Add(SectionTitle("通知"));
        panel.Children.Add(_balloonSwitch);
        panel.Children.Add(_notifyNewVersionSwitch);
        panel.Children.Add(_notifyDownloadCompletedSwitch);
        panel.Children.Add(_notifyDownloadFailedSwitch);
        panel.Children.Add(_notifyCheckFailedSwitch);
        panel.Children.Add(new TextBlock
        {
            Text = "通知历史保存在本机，可在主窗口工具栏「通知」或菜单「帮助 → 通知中心」查看；未读数量显示在工具栏按钮上。关闭气泡提醒后仍可在通知中心查看新版本通知。",
            FontSize = 11,
            Foreground = HintBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        panel.Children.Add(new TextBlock
        {
            Text = "AI 模型（用于翻译更新说明）请在主窗口工具栏「AI 模型」或菜单「AI → AI 模型配置...」中设置。",
            FontSize = 11,
            Foreground = HintBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        Content = new ScrollViewer
        {
            Content = panel,
            MaxHeight = 640,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

        PrimaryButtonClick += OnPrimaryButtonClick;
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var interval = double.IsNaN(_intervalBox.Value) ? 60 : (int)Math.Round(_intervalBox.Value);
        interval = Math.Clamp(interval, 0, 1440);

        // 基于原设置克隆，保留 AI 模型配置等本对话框不展示的字段
        var result = _source.Clone();
        result.GitHubToken = _tokenBox.Text.Trim();
        var apiBase = (_apiBaseBox.Text ?? "").Trim();
        if (apiBase.Length == 0) apiBase = "https://api.github.com";
        result.GitHubApiBaseUrl = apiBase;
        result.StartWithWindows = _windowsStartupSwitch.IsOn;
        result.StartMinimizedToTray = _startMinimizedSwitch.IsOn;
        result.AutoCheckIntervalMinutes = interval;
        result.CheckOnStartup = _startupSwitch.IsOn;
        result.SyncLocalVersionsOnCheck = _syncLocalSwitch.IsOn;
        result.CloseWindowAction = AppSettings.NormalizeCloseWindowAction(
            (_closeActionBox.SelectedItem as ComboBoxItem)?.Tag as string);
        result.AutoDownloadRecommendedAssets = _autoDownloadSwitch.IsOn;
        result.AutoOpenInstallerAfterDownload = _autoOpenInstallerSwitch.IsOn;
        var maxDownloads = double.IsNaN(_maxDownloadsBox.Value) ? 2 : (int)Math.Round(_maxDownloadsBox.Value);
        result.MaxConcurrentDownloads = Math.Clamp(maxDownloads, 1, 5);
        result.EnableTrayBalloonAlerts = _balloonSwitch.IsOn;
        result.NotifyOnNewVersion = _notifyNewVersionSwitch.IsOn;
        result.NotifyOnDownloadCompleted = _notifyDownloadCompletedSwitch.IsOn;
        result.NotifyOnDownloadFailed = _notifyDownloadFailedSwitch.IsOn;
        result.NotifyOnCheckFailed = _notifyCheckFailedSwitch.IsOn;
        Result = result;

        // 不取消，让对话框正常关闭
    }

    private static TextBlock SectionTitle(string text) => new()
    {
        Text = text,
        FontSize = 15,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        Margin = new Thickness(0, 8, 0, 0),
    };

    private static StackPanel Labeled(string label, FrameworkElement child)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = HintBrush });
        panel.Children.Add(child);
        return panel;
    }
}
