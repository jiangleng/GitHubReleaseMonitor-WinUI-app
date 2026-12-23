namespace GitHubReleaseMonitor.Services;

/// <summary>本地数据目录：%LocalAppData%\GitHubReleaseMonitor。</summary>
public static class AppPaths
{
    public static string DataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GitHubReleaseMonitor");

    public static string ProjectsFile => Path.Combine(DataDirectory, "projects.json");
    public static string SettingsFile => Path.Combine(DataDirectory, "settings.json");
    public static string TranslationCacheFile => Path.Combine(DataDirectory, "translation-cache.json");
    public static string LocalScanCacheFile => Path.Combine(DataDirectory, "local-scan-cache.json");
    public static string NotificationsFile => Path.Combine(DataDirectory, "notifications.json");
    public static string LogsDirectory => Path.Combine(DataDirectory, "logs");
}
