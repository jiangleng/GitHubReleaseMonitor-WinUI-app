using GitHubReleaseMonitor.Models;
using GitHubReleaseMonitor.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace GitHubReleaseMonitor.Dialogs;

public sealed class ProjectEditResult
{
    public required string Name { get; init; }
    public required string Owner { get; init; }
    public required string Repo { get; init; }
    public required string CurrentVersion { get; init; }
    public required bool IncludePrerelease { get; init; }
}

/// <summary>
/// 添加 / 编辑项目的 ContentDialog：纯代码构建 UI，避免额外 XAML 文件。
/// </summary>
public sealed class ProjectEditDialog : ContentDialog
{
    private static readonly SolidColorBrush ErrorBrush = new(Color.FromArgb(255, 209, 52, 56));
    private static readonly SolidColorBrush HintBrush = new(Color.FromArgb(255, 96, 94, 92));

    private readonly TextBox _nameBox = new()
    {
        PlaceholderText = "例如：FilmCraft（留空则使用仓库名）",
    };

    private readonly TextBox _repoBox = new()
    {
        PlaceholderText = "owner/repo 或 https://github.com/owner/repo",
    };

    private readonly TextBox _versionBox = new()
    {
        PlaceholderText = "例如：v0.20.0（留空则只显示最新发布，不判断是否更新）",
    };

    private readonly ToggleSwitch _prereleaseSwitch = new()
    {
        Header = "包含预发布版本 (Pre-release)",
        OnContent = "是",
        OffContent = "否",
    };

    private readonly TextBlock _errorText = new()
    {
        Foreground = ErrorBrush,
        TextWrapping = TextWrapping.Wrap,
        FontSize = 12,
        Visibility = Visibility.Collapsed,
    };

    private readonly Guid _id;
    private readonly IReadOnlyList<string> _existingRepoFullNames;

    public ProjectEditResult? Result { get; private set; }

    public ProjectEditDialog(ProjectConfig? existing, IEnumerable<string> existingRepoFullNames)
    {
        _id = existing?.Id ?? Guid.NewGuid();
        _existingRepoFullNames = existingRepoFullNames.ToList();

        Title = existing is null ? "添加项目" : "编辑项目";
        PrimaryButtonText = existing is null ? "添加并检查" : "保存";
        CloseButtonText = "取消";
        DefaultButton = ContentDialogButton.Primary;
        MinWidth = 460;

        var panel = new StackPanel { Spacing = 12, MinWidth = 420 };
        panel.Children.Add(Field("项目名称（可选）", _nameBox));
        panel.Children.Add(Field("GitHub 仓库", _repoBox, repoHint: true));
        panel.Children.Add(Field("当前版本（可选，如 v0.21.1）", _versionBox));
        panel.Children.Add(_prereleaseSwitch);
        panel.Children.Add(_errorText);
        Content = panel;

        if (existing is not null)
        {
            _nameBox.Text = existing.Name;
            _repoBox.Text = $"{existing.Owner}/{existing.Repo}";
            _versionBox.Text = existing.CurrentVersion;
            _prereleaseSwitch.IsOn = existing.IncludePrerelease;
        }

        PrimaryButtonClick += OnPrimaryButtonClick;
    }

    public ProjectConfig BuildConfig()
    {
        var result = Result!;
        return new ProjectConfig
        {
            Id = _id,
            Name = result.Name,
            Owner = result.Owner,
            Repo = result.Repo,
            CurrentVersion = result.CurrentVersion,
            IncludePrerelease = result.IncludePrerelease,
        };
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        // 默认取消关闭：只有所有校验通过后才把 Cancel 置回 false，
        // 让 ContentDialog 走正常的确认关闭路径（此时 ShowAsync 才会返回 Primary）。
        // 注意：不能在这里 Cancel=true 后再手动 Hide()，那样 ShowAsync 返回 None，
        // 调用方会误以为用户点了取消/关闭而没有保存。
        args.Cancel = true;

        var repoInput = _repoBox.Text.Trim();
        if (!GitHubService.TryParseRepo(repoInput, out var owner, out var repo))
        {
            ShowError("仓库格式无效。请输入 owner/repo 或 GitHub 仓库地址，例如 storytold/filmcraft 或 https://github.com/storytold/filmcraft");
            _repoBox.Focus(FocusState.Programmatic);
            return;
        }

        var fullName = $"{owner}/{repo}";
        if (_existingRepoFullNames.Any(n => string.Equals(n, fullName, StringComparison.OrdinalIgnoreCase)))
        {
            ShowError($"仓库 {fullName} 已在监控列表中。");
            _repoBox.Focus(FocusState.Programmatic);
            return;
        }

        var version = _versionBox.Text.Trim();
        if (version.Length > 0 && !VersionComparer.IsValid(version))
        {
            ShowError("当前版本格式无法识别。请使用形如 v1.2.3（可带 -beta.1 后缀）的版本号。");
            _versionBox.Focus(FocusState.Programmatic);
            return;
        }

        var name = _nameBox.Text.Trim();
        if (name.Length == 0) name = repo;

        Result = new ProjectEditResult
        {
            Name = name,
            Owner = owner,
            Repo = repo,
            CurrentVersion = version,
            IncludePrerelease = _prereleaseSwitch.IsOn,
        };

        args.Cancel = false; // 校验通过，允许对话框关闭并返回 Primary
    }

    private void ShowError(string message)
    {
        _errorText.Text = message;
        _errorText.Visibility = Visibility.Visible;
    }

    private static StackPanel Field(string label, TextBox box, bool repoHint = false)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = HintBrush });
        panel.Children.Add(box);
        if (repoHint)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "支持直接粘贴 GitHub 地址；至少需要指向一个存在的公开仓库。",
                FontSize = 11,
                Foreground = HintBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }
        return panel;
    }
}
