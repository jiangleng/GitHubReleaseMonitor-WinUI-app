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
    private readonly NumberBox _intervalBox;
    private readonly ToggleSwitch _startupSwitch;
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

        _intervalBox = new NumberBox
        {
            Minimum = 0,
            Maximum = 1440,
            SmallChange = 5,
            LargeChange = 15,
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

        var panel = new StackPanel { Spacing = 12, MinWidth = 420 };

        panel.Children.Add(Labeled(label: "GitHub Token", child: _tokenBox));
        panel.Children.Add(new TextBlock
        {
            Text = "Token 只需 public_repo 读权限（经典 Token 可勾选 repo 下的 public_repo；Fine-grained Token 给 Public repositories 只读即可）。匿名访问每小时仅 60 次请求；配置 Token 后为 5000 次/小时。",
            FontSize = 11,
            Foreground = HintBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        panel.Children.Add(Labeled(label: "自动检查间隔（分钟，0 = 关闭自动检查）", child: _intervalBox));
        panel.Children.Add(_startupSwitch);

        panel.Children.Add(new TextBlock
        {
            Text = "AI 模型（用于翻译更新说明）请在主窗口工具栏「AI 模型」或菜单「AI → AI 模型配置...」中设置。",
            FontSize = 11,
            Foreground = HintBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        Content = panel;

        PrimaryButtonClick += OnPrimaryButtonClick;
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var interval = double.IsNaN(_intervalBox.Value) ? 30 : (int)Math.Round(_intervalBox.Value);
        interval = Math.Clamp(interval, 0, 1440);

        // 基于原设置克隆，保留 AI 模型配置等本对话框不展示的字段
        var result = _source.Clone();
        result.GitHubToken = _tokenBox.Text.Trim();
        result.AutoCheckIntervalMinutes = interval;
        result.CheckOnStartup = _startupSwitch.IsOn;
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
