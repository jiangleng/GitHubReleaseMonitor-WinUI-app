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

    public string FilePath { get; }

    public SettingsStore(string? filePath = null) => FilePath = filePath ?? AppPaths.SettingsFile;

    public async Task<AppSettings> LoadAsync()
    {
        try
        {
            if (!File.Exists(FilePath)) return new AppSettings();
            var json = await File.ReadAllTextAsync(FilePath).ConfigureAwait(false);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            settings.AutoCheckIntervalMinutes = Math.Clamp(settings.AutoCheckIntervalMinutes, 0, 1440);
            settings.GitHubToken ??= "";
            settings.AiBaseUrl ??= "https://api.openai.com/v1";
            settings.AiApiKey ??= "";
            settings.AiModel ??= "";
            settings.AiTargetLanguage = string.IsNullOrWhiteSpace(settings.AiTargetLanguage)
                ? "简体中文"
                : settings.AiTargetLanguage.Trim();
            return settings;
        }
        catch (Exception)
        {
            return new AppSettings();
        }
    }

    public async Task SaveAsync(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            await File.WriteAllTextAsync(FilePath, json).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 保存设置失败不应导致崩溃
        }
    }
}
