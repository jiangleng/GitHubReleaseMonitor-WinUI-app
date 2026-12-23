using GitHubReleaseMonitor.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using Windows.UI;

namespace GitHubReleaseMonitor.Dialogs;

/// <summary>
/// 扫描本地软件前的选项对话框：选择扫描来源、自定义目录、递归深度与是否使用 GitHub 搜索。
/// </summary>
public sealed class ScanOptionsDialog : ContentDialog
{
    private static readonly SolidColorBrush ErrorBrush = new(Color.FromArgb(255, 209, 52, 56));
    private static readonly SolidColorBrush HintBrush = new(Color.FromArgb(255, 96, 94, 92));

    private readonly IntPtr _hwnd;
    private readonly List<string> _directories = new();

    private readonly CheckBox _installedBox = new()
    {
        Content = "已安装程序（Windows 注册表卸载列表）",
        IsChecked = true,
    };

    private readonly CheckBox _commonBox = new()
    {
        Content = @"常见程序目录（Program Files、Program Files (x86)、LocalAppData\Programs）",
        IsChecked = true,
    };

    private readonly CheckBox _customBox = new()
    {
        Content = "自定义目录（递归扫描 Git 仓库 / 便携软件 / Electron 应用）",
        IsChecked = false,
    };

    private readonly StackPanel _dirPanel = new() { Spacing = 4 };
    private readonly Button _addDirButton = new() { Content = "添加目录..." };
    private readonly StackPanel _customSection;
    private readonly ComboBox _depthBox = new();
    private readonly CheckBox _searchBox = new()
    {
        Content = "对未识别的软件调用 GitHub 仓库搜索（按名称匹配）",
        IsChecked = true,
    };
    private readonly CheckBox _prereleaseBox = new()
    {
        Content = "导入后监控预发布版本 (Pre-release)",
        IsChecked = false,
    };
    private readonly TextBlock _errorText = new()
    {
        Foreground = ErrorBrush,
        TextWrapping = TextWrapping.Wrap,
        FontSize = 12,
        Visibility = Visibility.Collapsed,
    };

    public ScanOptions? Options { get; private set; }

    public ScanOptionsDialog(IntPtr hwnd)
    {
        _hwnd = hwnd;

        Title = "扫描本地软件";
        PrimaryButtonText = "开始扫描";
        CloseButtonText = "取消";
        DefaultButton = ContentDialogButton.Primary;
        Resources["ContentDialogMaxWidth"] = 700.0;

        _depthBox.Items.Add(new ComboBoxItem { Content = "1 层（仅所选目录）" });
        _depthBox.Items.Add(new ComboBoxItem { Content = "2 层（所选目录 + 下一层，推荐）" });
        _depthBox.Items.Add(new ComboBoxItem { Content = "3 层" });
        _depthBox.Items.Add(new ComboBoxItem { Content = "4 层" });
        _depthBox.SelectedIndex = 1;

        _addDirButton.Click += OnAddDirectoryClick;
        _customBox.Checked += (_, _) => UpdateCustomControls();
        _customBox.Unchecked += (_, _) => UpdateCustomControls();

        var hint = new TextBlock
        {
            Text = "直接证据（Git remote、app-update.yml、package.json、README 链接、注册表 URL）会优先识别；" +
                   "其余软件按名称搜索 GitHub，匿名搜索每小时仅 10 次，建议在“设置”中配置 Token。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = HintBrush,
            FontSize = 12,
        };

        _customSection = new StackPanel { Spacing = 6, Margin = new Thickness(28, 0, 0, 0) };
        _customSection.Children.Add(new TextBlock
        {
            Text = "递归深度（1 表示只扫描所选目录，2 表示同时扫描其下一层子目录，依此类推）：",
            FontSize = 12,
            Foreground = HintBrush,
            TextWrapping = TextWrapping.Wrap,
        });
        _customSection.Children.Add(_depthBox);
        _customSection.Children.Add(_addDirButton);

        var dirScroller = new ScrollViewer
        {
            Content = _dirPanel,
            MaxHeight = 110,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        _customSection.Children.Add(dirScroller);

        var panel = new StackPanel { Spacing = 12, MinWidth = 520 };
        panel.Children.Add(_installedBox);
        panel.Children.Add(_commonBox);
        panel.Children.Add(_customBox);
        panel.Children.Add(_customSection);
        panel.Children.Add(_searchBox);
        panel.Children.Add(new TextBlock
        {
            Text = "默认只监控正式版本；开启后导入的项目会把预发布版本 (Pre-release) 也作为最新版提示，可随时在“编辑项目”中修改。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = HintBrush,
            FontSize = 12,
            Margin = new Thickness(28, -6, 0, 0),
        });
        panel.Children.Add(_prereleaseBox);
        panel.Children.Add(hint);
        panel.Children.Add(_errorText);
        Content = panel;

        UpdateCustomControls();
        PrimaryButtonClick += OnPrimaryButtonClick;
    }

    private void UpdateCustomControls()
    {
        var enabled = _customBox.IsChecked == true;
        _customSection.IsHitTestVisible = enabled;
        _dirPanel.IsHitTestVisible = enabled;
        _addDirButton.IsEnabled = enabled;
        _depthBox.IsEnabled = enabled && _directories.Count > 0;
        _customSection.Opacity = enabled ? 1.0 : 0.5;
    }

    private void RebuildDirectoryList()
    {
        _dirPanel.Children.Clear();
        if (_directories.Count == 0)
        {
            _dirPanel.Children.Add(new TextBlock
            {
                Text = "尚未添加目录。",
                FontSize = 12,
                Foreground = HintBrush,
            });
        }

        foreach (var dir in _directories.ToList())
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var text = new TextBlock
            {
                Text = dir,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12,
            };
            row.Children.Add(text);

            var remove = new Button
            {
                Content = "移除",
                Tag = dir,
                FontSize = 12,
                Padding = new Thickness(8, 2, 8, 2),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(remove, 1);
            remove.Click += (_, _) =>
            {
                _directories.Remove(dir);
                RebuildDirectoryList();
            };
            row.Children.Add(remove);

            _dirPanel.Children.Add(row);
        }

        _depthBox.IsEnabled = _customBox.IsChecked == true && _directories.Count > 0;
    }

    private async void OnAddDirectoryClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            if (_hwnd != IntPtr.Zero)
                WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);

            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;
            if (!_directories.Contains(folder.Path, StringComparer.OrdinalIgnoreCase))
            {
                _directories.Add(folder.Path);
                RebuildDirectoryList();
            }
            _customBox.IsChecked = true;
            UpdateCustomControls();
        }
        catch (Exception ex)
        {
            ShowError($"无法打开目录选择器：{ex.Message}");
        }
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var installed = _installedBox.IsChecked == true;
        var common = _commonBox.IsChecked == true;
        var custom = _customBox.IsChecked == true;
        var dirs = custom ? _directories.ToList() : new List<string>();

        if (!installed && !common && dirs.Count == 0)
        {
            args.Cancel = true;
            ShowError("请至少选择一种扫描来源（自定义目录需要先点击“添加目录...”）。");
            return;
        }

        Options = new ScanOptions
        {
            ScanInstalledPrograms = installed,
            ScanCommonProgramDirs = common,
            ScanCustomDirectories = dirs.Count > 0,
            CustomDirectories = dirs,
            MaxDepth = (_depthBox.SelectedIndex < 0 ? 1 : _depthBox.SelectedIndex) + 1,
            UseGitHubSearch = _searchBox.IsChecked == true,
            IncludePrerelease = _prereleaseBox.IsChecked == true,
        };
        args.Cancel = false;
    }

    private void ShowError(string message)
    {
        _errorText.Text = message;
        _errorText.Visibility = Visibility.Visible;
    }
}
