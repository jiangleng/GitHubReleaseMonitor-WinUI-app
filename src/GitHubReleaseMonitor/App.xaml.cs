using Microsoft.UI.Xaml;

namespace GitHubReleaseMonitor;

public partial class App : Application
{
    private static Window? s_mainWindow;
    private static Mutex? s_instanceMutex;
    private static EventWaitHandle? s_activateEvent;
    private const string MutexName = @"Local\GitHubReleaseMonitor_SingleInstance_Mutex";
    private const string ActivateEventName = @"Local\GitHubReleaseMonitor_SingleInstance_Activate";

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
        bool createdNew;
        try
        {
            s_instanceMutex = new Mutex(initiallyOwned: true, MutexName, out createdNew);
        }
        catch
        {
            createdNew = true;
        }

        if (!createdNew)
        {
            try
            {
                using var existing = EventWaitHandle.OpenExisting(ActivateEventName);
                existing.Set();
                Services.AppLog.Info("检测到已有实例运行，已通知其恢复主窗口并退出新实例");
            }
            catch (Exception ex)
            {
                Services.AppLog.Warn($"通知已有实例失败: {ex.Message}");
            }
            Environment.Exit(0);
            return;
        }

        try
        {
            s_activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            var listener = new Thread(() =>
            {
                try
                {
                    while (s_activateEvent.WaitOne())
                    {
                        s_mainWindow?.DispatcherQueue.TryEnqueue(() =>
                        {
                            if (s_mainWindow is MainWindow mw) mw.ActivateFromSecondInstance();
                        });
                    }
                }
                catch { /* ignore shutdown */ }
            }) { IsBackground = true, Name = "SingleInstanceActivation" };
            listener.Start();
        }
        catch (Exception ex)
        {
            Services.AppLog.Warn($"创建单实例监听失败: {ex.Message}");
        }

        Services.AppLog.Info($"应用启动: v{typeof(App).Assembly.GetName().Version}, 日志目录={Services.AppLog.LogDirectory}");
        s_mainWindow = new MainWindow();
        s_mainWindow.Activate();
    }
}
