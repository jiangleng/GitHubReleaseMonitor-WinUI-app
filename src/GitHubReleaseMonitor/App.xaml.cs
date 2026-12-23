using Microsoft.UI.Xaml;

namespace GitHubReleaseMonitor;

public partial class App : Application
{
    private static Window? s_mainWindow;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        s_mainWindow = new MainWindow();
        s_mainWindow.Activate();
    }
}
