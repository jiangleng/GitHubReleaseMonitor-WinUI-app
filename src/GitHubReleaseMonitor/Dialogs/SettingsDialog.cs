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
        Result = result;

        // 不取消，让对话框正常关闭
    }

    private static StackPanel Labeled(string label, FrameworkElement child)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = HintBrush });
        panel.Children.Add(child);
        return panel;
    }
}
