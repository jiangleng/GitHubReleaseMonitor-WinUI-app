using Microsoft.Win32;

namespace GitHubReleaseMonitor.Services;

/// <summary>管理当前用户登录 Windows 后自动启动（HKCU Run）。</summary>
public static class StartupManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "GitHubReleaseMonitor";

    public static bool TryApply(bool enable, out string? error)
    {
        error = null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                error = "无法打开当前用户启动项注册表";
                return false;
            }

            if (enable)
            {
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                {
                    error = "无法确定当前程序路径";
                    return false;
                }
                var command = $"\"{exePath}\" --startup";
                key.SetValue(ValueName, command, RegistryValueKind.String);
                AppLog.Info($"已写入开机启动项: {command}");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                AppLog.Info("已移除开机启动项");
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            AppLog.Warn($"更新开机启动项失败（enable={enable}）: {ex.Message}");
            return false;
        }
    }
}
