using System.Text.Encodings.Web;
using System.Text.Json;
using GitHubReleaseMonitor.Models;

namespace GitHubReleaseMonitor.Services;

/// <summary>通知历史持久化（notifications.json，原子写入，最多保留最近 100 条）。</summary>
public sealed class NotificationStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly SemaphoreSlim _gate = new(1, 1);

    public string FilePath { get; }

    public NotificationStore(string? filePath = null) => FilePath = filePath ?? AppPaths.NotificationsFile;

    public async Task<List<AppNotification>> LoadAsync()
    {
        try
        {
            if (!File.Exists(FilePath)) return new List<AppNotification>();
            var json = await File.ReadAllTextAsync(FilePath).ConfigureAwait(false);
            var list = JsonSerializer.Deserialize<List<AppNotification>>(json, JsonOptions) ?? new List<AppNotification>();
            return list
                .Where(n => n is not null)
                .OrderByDescending(n => n.CreatedAt)
                .Take(100)
                .ToList();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"读取通知历史失败，将使用空列表: {ex.Message}");
            try
            {
                if (File.Exists(FilePath))
                    File.Move(FilePath, FilePath + ".broken." + DateTime.Now.ToString("yyyyMMddHHmmss"), overwrite: true);
            }
            catch { /* ignore */ }
            return new List<AppNotification>();
        }
    }

    public async Task SaveAsync(IReadOnlyList<AppNotification> notifications)
    {
        var ordered = notifications
            .OrderByDescending(n => n.CreatedAt)
            .Take(100)
            .ToList();
        var json = JsonSerializer.Serialize(ordered, JsonOptions);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temp = FilePath + ".tmp";
            await File.WriteAllTextAsync(temp, json).ConfigureAwait(false);
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"保存通知历史失败: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }
}
