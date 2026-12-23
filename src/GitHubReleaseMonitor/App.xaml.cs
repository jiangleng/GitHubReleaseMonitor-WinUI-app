using Microsoft.UI.Xaml;

namespace GitHubReleaseMonitor;

public partial class App : Application
{
    private static Window? s_mainWindow;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            Services.AppLog.Error($"未处理异常: {e.Message}", e.Exception);
            // 保持 WinUI 默认行为（不设 Handled=true），便于崩溃可见
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Services.AppLog.Info($"应用启动: v{typeof(App).Assembly.GetName().Version}, 日志目录={Services.AppLog.LogDirectory}");
        s_mainWindow = new MainWindow();
        s_mainWindow.Activate();
    }
}
