using System.Text;

namespace GitHubReleaseMonitor.Services;

/// <summary>
/// 轻量级本地调试日志：写入 %LocalAppData%\GitHubReleaseMonitor\logs\app-yyyyMMdd.log。
/// 日志写入失败不会影响程序运行；严禁在日志中写入 API Key / Token 等敏感信息。
/// </summary>
public static class AppLog
{
    private static readonly object Gate = new();
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static bool _cleanupDone;

    public static string LogDirectory => AppPaths.LogsDirectory;

    public static void Info(string message) => Write("INFO", message, null);

    public static void Warn(string message) => Write("WARN", message, null);

    public static void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    private static void Write(string level, string message, Exception? exception)
    {
        try
        {
            var now = DateTimeOffset.Now;
            var sb = new StringBuilder();
            sb.Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff"))
              .Append(" [").Append(level).Append("] ")
              .Append(message);
            if (exception is not null)
                sb.Append(" | ").Append(exception.GetType().Name).Append(": ").Append(exception.Message);

            lock (Gate)
            {
                var dir = AppPaths.LogsDirectory;
                Directory.CreateDirectory(dir);

                if (!_cleanupDone)
                {
                    _cleanupDone = true;
                    try
                    {
                        var cutoff = DateTime.Now.AddDays(-30);
                        foreach (var file in Directory.EnumerateFiles(dir, "app-*.log"))
                        {
                            if (File.GetLastWriteTime(file) < cutoff)
                                File.Delete(file);
                        }
                    }
                    catch { /* 清理旧日志失败不影响写入 */ }
                }

                var path = Path.Combine(dir, $"app-{now:yyyyMMdd}.log");
                File.AppendAllText(path, sb.ToString() + Environment.NewLine, Utf8NoBom);
            }
        }
        catch
        {
            // 日志失败不能导致程序崩溃
        }
    }
}
