using System.Text.Encodings.Web;
using System.Text.Json;
using GitHubReleaseMonitor.Models;

namespace GitHubReleaseMonitor.Services;

/// <summary>项目列表持久化（JSON 文件，原子写入）。</summary>
public sealed class ProjectStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly SemaphoreSlim _gate = new(1, 1);

    public string FilePath { get; }

    public ProjectStore(string? filePath = null) => FilePath = filePath ?? AppPaths.ProjectsFile;

    public async Task<List<ProjectConfig>> LoadAsync()
    {
        try
        {
            if (!File.Exists(FilePath)) return new List<ProjectConfig>();
            var json = await File.ReadAllTextAsync(FilePath).ConfigureAwait(false);
            var list = JsonSerializer.Deserialize<List<ProjectConfig>>(json, JsonOptions) ?? new List<ProjectConfig>();
            foreach (var p in list)
            {
                p.Name ??= "";
                p.Owner ??= "";
                p.Repo ??= "";
                p.CurrentVersion ??= "";
                p.CachedRelease ??= null;
            }
            return list;
        }
        catch (Exception)
        {
            // 配置损坏时不阻塞启动：把坏文件改名备份，返回空列表
            try
            {
                if (File.Exists(FilePath))
                    File.Move(FilePath, FilePath + ".broken." + DateTime.Now.ToString("yyyyMMddHHmmss"), overwrite: true);
            }
            catch { /* ignore */ }
            return new List<ProjectConfig>();
        }
    }

    public async Task SaveAsync(IReadOnlyList<ProjectConfig> projects)
    {
        var json = JsonSerializer.Serialize(projects, JsonOptions);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temp = FilePath + ".tmp";
            await File.WriteAllTextAsync(temp, json).ConfigureAwait(false);
            File.Move(temp, FilePath, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>应用设置持久化。</summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly SemaphoreSlim _gate = new(1, 1);

    public string FilePath { get; }

    public SettingsStore(string? filePath = null) => FilePath = filePath ?? AppPaths.SettingsFile;

    public async Task<AppSettings> LoadAsync()
    {
        try
        {
            if (!File.Exists(FilePath))
                return new AppSettings { SettingsVersion = AppSettings.CurrentSettingsVersion };

            var json = await File.ReadAllTextAsync(FilePath).ConfigureAwait(false);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();

            // v2 迁移：旧版默认自动检查间隔为 30 分钟，升级为每小时（60 分钟）；用户自定义的其他值保留
            if (settings.SettingsVersion < AppSettings.CurrentSettingsVersion)
            {
                if (settings.AutoCheckIntervalMinutes == 30)
                    settings.AutoCheckIntervalMinutes = 60;
                settings.SettingsVersion = AppSettings.CurrentSettingsVersion;
            }

            settings.AutoCheckIntervalMinutes = Math.Clamp(settings.AutoCheckIntervalMinutes, 0, 1440);
            settings.GitHubToken ??= "";
            settings.GitHubApiBaseUrl = string.IsNullOrWhiteSpace(settings.GitHubApiBaseUrl)
                ? "https://api.github.com"
                : settings.GitHubApiBaseUrl.Trim().TrimEnd('/');
            settings.AcknowledgedUpdates = NormalizeAcknowledgedUpdates(settings.AcknowledgedUpdates);
            settings.AiBaseUrl ??= "https://api.openai.com/v1";
            settings.AiApiKey ??= "";
            settings.AiModel ??= "";
            settings.AiTargetLanguage = string.IsNullOrWhiteSpace(settings.AiTargetLanguage)
                ? "简体中文"
                : settings.AiTargetLanguage.Trim();
            settings.AiMaxConcurrency = Math.Clamp(settings.AiMaxConcurrency <= 0 ? 3 : settings.AiMaxConcurrency, 1, 6);
            settings.AiCustomPrompt ??= "";
            settings.AiGlossary ??= "";
            settings.MaxConcurrentDownloads = Math.Clamp(settings.MaxConcurrentDownloads <= 0 ? 2 : settings.MaxConcurrentDownloads, 1, 5);
            return settings;
        }
        catch (Exception)
        {
            return new AppSettings();
        }
    }

    private static Dictionary<string, string> NormalizeAcknowledgedUpdates(Dictionary<string, string>? source)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (source is null) return result;
        foreach (var (repo, tag) in source)
        {
            if (string.IsNullOrWhiteSpace(repo) || string.IsNullOrWhiteSpace(tag)) continue;
            result[repo.Trim().ToLowerInvariant()] = tag.Trim();
        }
        return result;
    }

    public async Task SaveAsync(AppSettings settings)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            settings.SettingsVersion = AppSettings.CurrentSettingsVersion;
            settings.AcknowledgedUpdates = NormalizeAcknowledgedUpdates(settings.AcknowledgedUpdates);
            settings.GitHubApiBaseUrl = string.IsNullOrWhiteSpace(settings.GitHubApiBaseUrl)
                ? "https://api.github.com"
                : settings.GitHubApiBaseUrl.Trim().TrimEnd('/');
            settings.AiTargetLanguage = string.IsNullOrWhiteSpace(settings.AiTargetLanguage)
                ? "简体中文"
                : settings.AiTargetLanguage.Trim();
            settings.AiMaxConcurrency = Math.Clamp(settings.AiMaxConcurrency <= 0 ? 3 : settings.AiMaxConcurrency, 1, 6);
            settings.AiCustomPrompt ??= "";
            settings.AiGlossary ??= "";
            settings.MaxConcurrentDownloads = Math.Clamp(settings.MaxConcurrentDownloads <= 0 ? 2 : settings.MaxConcurrentDownloads, 1, 5);
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            // 原子写入，避免写入中断导致设置文件损坏
            var temp = FilePath + ".tmp";
            await File.WriteAllTextAsync(temp, json).ConfigureAwait(false);
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception)
        {
            // 保存设置失败不应导致崩溃
        }
        finally
        {
            _gate.Release();
        }
    }
}
