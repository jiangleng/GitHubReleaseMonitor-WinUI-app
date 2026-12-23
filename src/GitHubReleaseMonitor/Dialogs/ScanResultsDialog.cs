using GitHubReleaseMonitor.Models;
using GitHubReleaseMonitor.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace GitHubReleaseMonitor.Dialogs;

/// <summary>
/// 扫描结果对话框：展示候选项目（本地软件 + GitHub 仓库 + 本地版本），用户勾选后导入。
/// </summary>
public sealed class ScanResultsDialog : ContentDialog
{
    private static readonly SolidColorBrush ErrorBrush = new(Color.FromArgb(255, 209, 52, 56));
    private static readonly SolidColorBrush HintBrush = new(Color.FromArgb(255, 96, 94, 92));
    private static readonly SolidColorBrush RowBorderBrush = new(Color.FromArgb(40, 128, 128, 128));
    private static readonly SolidColorBrush MediumBrush = new(Color.FromArgb(255, 157, 93, 0));

    private readonly IReadOnlyList<ScanCandidate> _candidates;
    private readonly List<CheckBox> _checkBoxes = new();
    private readonly Dictionary<ScanCandidate, TextBox> _repoBoxes = new();
    private CheckBox _prereleaseBox = null!;
    private readonly TextBlock _errorText = new()
    {
        Foreground = ErrorBrush,
        TextWrapping = TextWrapping.Wrap,
        FontSize = 12,
        Visibility = Visibility.Collapsed,
    };

    /// <summary>点击“导入选中项”后选中的候选（仅包含未在监控列表中的项目）。</summary>
    public IReadOnlyList<ScanCandidate> SelectedCandidates { get; private set; } = Array.Empty<ScanCandidate>();

    /// <summary>导入的项目是否包含预发布版本 (Pre-release)。</summary>
    public bool IncludePrerelease => _prereleaseBox.IsChecked == true;

    public ScanResultsDialog(IReadOnlyList<ScanCandidate> candidates, IReadOnlyList<string> warnings, bool includePrerelease = false)
    {
        _candidates = candidates;

        Title = "扫描结果";
        PrimaryButtonText = "导入选中项";
        CloseButtonText = "取消";
        DefaultButton = ContentDialogButton.Primary;
        Resources["ContentDialogMaxWidth"] = 760.0;

        var panel = new StackPanel { Spacing = 10, MinWidth = 580 };

        _prereleaseBox = new CheckBox
        {
            Content = "导入后监控预发布版本 (Pre-release)",
            IsChecked = includePrerelease,
        };

        var importable = candidates.Count(c => !c.AlreadyMonitored);
        var summary = new TextBlock
        {
            Text = importable > 0
                ? $"共发现 {candidates.Count} 个候选项目，其中可直接导入 {importable} 个。勾选后点击“导入选中项”，导入的项目会立即检查更新。"
                : $"共发现 {candidates.Count} 个候选项目，但全部已在监控列表中，无需导入。",
            TextWrapping = TextWrapping.Wrap,
        };
        panel.Children.Add(summary);
        panel.Children.Add(_prereleaseBox);

        if (warnings.Count > 0)
        {
            var warningText = new TextBlock
            {
                Text = string.Join("\n", warnings.Take(4)) + (warnings.Count > 4 ? $"\n……另有 {warnings.Count - 4} 条提示" : ""),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = HintBrush,
            };
            panel.Children.Add(warningText);
        }

        if (candidates.Count > 0)
        {
            var selectButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var selectAll = new Button { Content = "全选", FontSize = 12, Padding = new Thickness(10, 4, 10, 4) };
            var selectNone = new Button { Content = "全不选", FontSize = 12, Padding = new Thickness(10, 4, 10, 4) };
            var selectExact = new Button { Content = "仅选置信度高的", FontSize = 12, Padding = new Thickness(10, 4, 10, 4) };
            selectAll.Click += (_, _) => SetSelection(_ => true);
            selectNone.Click += (_, _) => SetSelection(_ => false);
            selectExact.Click += (_, _) => SetSelection(c => c.Confidence == ScanConfidence.High);
            selectButtons.Children.Add(selectAll);
            selectButtons.Children.Add(selectNone);
            selectButtons.Children.Add(selectExact);

            var hint = new TextBlock
            {
                Text = "请核对“名称 → 仓库”的对应关系；仓库可直接改为 owner/repo，导入后可随时编辑或删除。",
                FontSize = 12,
                Foreground = HintBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0),
            };
            selectButtons.Children.Add(hint);
            panel.Children.Add(selectButtons);

            var rowsPanel = new StackPanel { Spacing = 6 };
            foreach (var candidate in candidates)
                rowsPanel.Children.Add(BuildRow(candidate));

            var scroller = new ScrollViewer
            {
                Content = rowsPanel,
                MaxHeight = 400,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };
            panel.Children.Add(scroller);
        }

        panel.Children.Add(_errorText);
        Content = panel;

        IsPrimaryButtonEnabled = importable > 0;
        PrimaryButtonClick += OnPrimaryButtonClick;
    }

    private FrameworkElement BuildRow(ScanCandidate candidate)
    {
        var row = new Border
        {
            BorderBrush = RowBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 8, 10, 8),
        };

        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var checkBox = new CheckBox
        {
            IsChecked = candidate.IsSelected && !candidate.AlreadyMonitored,
            IsEnabled = candidate.IsSelectable,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Top,
        };
        candidate.IsSelected = checkBox.IsChecked == true && !candidate.AlreadyMonitored;
        checkBox.Checked += (_, _) => candidate.IsSelected = true;
        checkBox.Unchecked += (_, _) => candidate.IsSelected = false;
        _checkBoxes.Add(checkBox);
        grid.Children.Add(checkBox);

        var textPanel = new StackPanel { Spacing = 2 };
        var title = new TextBlock
        {
            Text = candidate.NameWithState,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Opacity = candidate.AlreadyMonitored ? 0.6 : 1.0,
        };
        textPanel.Children.Add(title);

        var repoBox = new TextBox
        {
            Text = candidate.RepoFullName,
            PlaceholderText = "owner/repo",
            FontSize = 12,
            MinWidth = 280,
            HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = candidate.IsSelectable && !candidate.AlreadyMonitored,
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 2, 0, 0),
        };
        _repoBoxes[candidate] = repoBox;
        textPanel.Children.Add(repoBox);

        var repoLine = new TextBlock
        {
            Text = candidate.RepoLine,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = candidate.Confidence == ScanConfidence.Low ? MediumBrush : null,
        };
        textPanel.Children.Add(repoLine);

        if (!string.IsNullOrWhiteSpace(candidate.SourceLine))
        {
            textPanel.Children.Add(new TextBlock
            {
                Text = candidate.SourceLine,
                FontSize = 11,
                Foreground = HintBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            });
        }

        Grid.SetColumn(textPanel, 1);
        grid.Children.Add(textPanel);
        row.Child = grid;
        return row;
    }

    private void SetSelection(Func<ScanCandidate, bool> predicate)
    {
        for (var i = 0; i < _candidates.Count; i++)
        {
            var candidate = _candidates[i];
            if (candidate.AlreadyMonitored) continue;
            var selected = predicate(candidate);
            candidate.IsSelected = selected;
            if (i < _checkBoxes.Count) _checkBoxes[i].IsChecked = selected;
        }
        _errorText.Visibility = Visibility.Collapsed;
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var selected = _candidates.Where(c => c.IsSelected && !c.AlreadyMonitored).ToList();
        if (selected.Count == 0)
        {
            args.Cancel = true;
            _errorText.Text = "请至少勾选一个候选项目，或点击“取消”关闭。";
            _errorText.Visibility = Visibility.Visible;
            return;
        }

        var errors = new List<string>();
        foreach (var candidate in selected)
        {
            if (!_repoBoxes.TryGetValue(candidate, out var box)) continue;
            var input = box.Text.Trim();
            if (!GitHubService.TryParseRepo(input, out var owner, out var repo))
            {
                errors.Add($"“{candidate.Name}”的仓库“{input}”不是有效的 owner/repo");
                continue;
            }
            candidate.Owner = owner;
            candidate.Repo = repo;
        }
        if (errors.Count > 0)
        {
            args.Cancel = true;
            _errorText.Text = string.Join("\n", errors.Take(4));
            _errorText.Visibility = Visibility.Visible;
            return;
        }

        var duplicate = selected
            .GroupBy(c => c.RepoFullName, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();
        if (duplicate.Count > 0)
        {
            args.Cancel = true;
            _errorText.Text = "以下仓库被多个候选项目选中，请取消勾选或修改仓库：" + string.Join("、", duplicate);
            _errorText.Visibility = Visibility.Visible;
            return;
        }

        _errorText.Visibility = Visibility.Collapsed;
        SelectedCandidates = selected;
        args.Cancel = false;
    }
}
