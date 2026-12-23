using GitHubReleaseMonitor.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace GitHubReleaseMonitor.Dialogs;

/// <summary>
/// 通知中心：查看历史通知、未读状态，并可跳转到对应项目或全部已读/清空。
/// 通过 SelectedProjectId / MarkAllReadRequested / ClearRequested 把操作交回主窗口执行。
/// </summary>
public sealed class NotificationsDialog : ContentDialog
{
    private static readonly SolidColorBrush HintBrush = new(Color.FromArgb(255, 96, 94, 92));
    private static readonly SolidColorBrush RowBackground = new(Color.FromArgb(16, 128, 128, 128));
    private static readonly SolidColorBrush RowBorder = new(Color.FromArgb(40, 128, 128, 128));
    private static readonly SolidColorBrush UnreadBrush = new(Color.FromArgb(255, 0, 120, 212));

    public Guid? SelectedProjectId { get; private set; }
    public Guid? SelectedNotificationId { get; private set; }
    public bool MarkAllReadRequested { get; private set; }
    public bool ClearRequested { get; private set; }

    public NotificationsDialog(IReadOnlyList<AppNotification> notifications, int unreadCount)
    {
        Title = "通知中心";
        PrimaryButtonText = "全部标为已读";
        SecondaryButtonText = "清空记录";
        CloseButtonText = "关闭";
        DefaultButton = ContentDialogButton.Close;
        IsPrimaryButtonEnabled = unreadCount > 0;
        IsSecondaryButtonEnabled = notifications.Count > 0;
        MinWidth = 560;

        var panel = new StackPanel { Spacing = 10, MinWidth = 520 };

        var header = notifications.Count == 0
            ? "暂无通知。发现新版本、下载完成/失败或检查失败时，记录会保存在这里。"
            : $"共 {notifications.Count} 条通知，其中未读 {unreadCount} 条。点击“查看项目”可跳转到对应项目；历史记录保存在本机。";
        panel.Children.Add(new TextBlock
        {
            Text = header,
            FontSize = 12,
            Foreground = HintBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        if (notifications.Count > 0)
        {
            var listPanel = new StackPanel { Spacing = 8 };
            foreach (var notification in notifications)
                listPanel.Children.Add(BuildRow(notification));

            panel.Children.Add(new ScrollViewer
            {
                Content = listPanel,
                MaxHeight = 430,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            });
        }

        Content = panel;

        PrimaryButtonClick += (_, _) => MarkAllReadRequested = true;
        SecondaryButtonClick += (_, _) => ClearRequested = true;
    }

    private FrameworkElement BuildRow(AppNotification notification)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new FontIcon
        {
            Glyph = notification.KindGlyph,
            FontSize = 18,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
        };
        Grid.SetColumn(icon, 0);
        grid.Children.Add(icon);

        var stack = new StackPanel { Spacing = 3 };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (!notification.IsRead)
        {
            titleRow.Children.Add(new Border
            {
                Width = 8,
                Height = 8,
                CornerRadius = new CornerRadius(4),
                Background = UnreadBrush,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        titleRow.Children.Add(new TextBlock
        {
            Text = notification.Title,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        stack.Children.Add(titleRow);

        stack.Children.Add(new TextBlock
        {
            Text = notification.Message,
            FontSize = 12,
            Foreground = HintBrush,
            TextWrapping = TextWrapping.Wrap,
        });
        stack.Children.Add(new TextBlock
        {
            Text = $"{notification.KindDisplay} · {notification.CreatedAtDisplay}",
            FontSize = 11,
            Foreground = HintBrush,
        });

        Grid.SetColumn(stack, 1);
        grid.Children.Add(stack);

        if (notification.ProjectId is not null)
        {
            var openButton = new Button
            {
                Content = "查看项目",
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(openButton, "在详情页中查看对应项目");
            openButton.Click += (_, _) =>
            {
                SelectedProjectId = notification.ProjectId;
                SelectedNotificationId = notification.Id;
                Hide();
            };
            Grid.SetColumn(openButton, 2);
            grid.Children.Add(openButton);
        }

        return new Border
        {
            Background = RowBackground,
            BorderBrush = RowBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10, 12, 10),
            Opacity = notification.IsRead ? 0.72 : 1.0,
            Child = grid,
        };
    }
}
