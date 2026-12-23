using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace GitHubReleaseMonitor.Services;

/// <summary>一条翻译缓存记录。</summary>
public sealed class TranslationCacheEntry
{
    public string TranslatedBody { get; set; } = "";
    public string SourceHash { get; set; } = "";
    public string Model { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// AI 译文本地缓存（%LocalAppData%\GitHubReleaseMonitor\translation-cache.json）。
/// 缓存键 = 项目(owner/repo) + Release 版本(Tag) + 目标语言；同时校验原文哈希，原文变化时缓存自动失效。
/// </summary>
public sealed class TranslationCacheStore
{
    private const int MaxEntries = 500;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, TranslationCacheEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private bool _loaded;

    public string FilePath { get; }

    public TranslationCacheStore(string? filePath = null) => FilePath = filePath ?? AppPaths.TranslationCacheFile;

    public static string BuildKey(string repoFullName, string tagName, string targetLanguage) =>
        $"{repoFullName.Trim().ToLowerInvariant()}@{tagName.Trim()}|{targetLanguage.Trim()}";

    private static string ComputeSourceHash(string markdown, string? configFingerprint = null) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            (markdown ?? "") + "\n\u001f\n" + (configFingerprint ?? ""))));

    /// <summary>命中且原文哈希、翻译配置指纹均一致时返回译文，否则返回 null。</summary>
    public async Task<string?> TryGetAsync(
        string repoFullName,
        string tagName,
        string targetLanguage,
        string originalMarkdown,
        string? configFingerprint = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoFullName) || string.IsNullOrWhiteSpace(tagName)) return null;

        var key = BuildKey(repoFullName, tagName, targetLanguage);
        var hash = ComputeSourceHash(originalMarkdown, configFingerprint);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedLockedAsync(ct).ConfigureAwait(false);
            if (!_entries.TryGetValue(key, out var entry)) return null;
            if (!string.Equals(entry.SourceHash, hash, StringComparison.OrdinalIgnoreCase))
            {
                AppLog.Warn($"翻译缓存与当前原文或翻译配置不一致，忽略旧译文: {key}");
                return null;
            }
            return string.IsNullOrWhiteSpace(entry.TranslatedBody) ? null : entry.TranslatedBody;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetAsync(
        string repoFullName,
        string tagName,
        string targetLanguage,
        string originalMarkdown,
        string translatedBody,
        string model,
        string? configFingerprint = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoFullName) ||
            string.IsNullOrWhiteSpace(tagName) ||
            string.IsNullOrWhiteSpace(translatedBody))
            return;

        var key = BuildKey(repoFullName, tagName, targetLanguage);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedLockedAsync(ct).ConfigureAwait(false);
            _entries[key] = new TranslationCacheEntry
            {
                TranslatedBody = translatedBody,
                SourceHash = ComputeSourceHash(originalMarkdown, configFingerprint),
                Model = model ?? "",
                CreatedAt = DateTimeOffset.Now,
            };

            if (_entries.Count > MaxEntries)
            {
                foreach (var old in _entries.OrderBy(kv => kv.Value.CreatedAt).Take(_entries.Count - MaxEntries).ToList())
                    _entries.Remove(old.Key);
            }

            await SaveLockedAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLog.Warn($"写入翻译缓存失败: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>当前缓存条目数（会先加载缓存文件）。</summary>
    public async Task<int> GetCountAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedLockedAsync(ct).ConfigureAwait(false);
            return _entries.Count;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>清空全部翻译缓存，返回清除的条目数。</summary>
    public async Task<int> ClearAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedLockedAsync(ct).ConfigureAwait(false);
            var removed = _entries.Count;
            _entries.Clear();
            try
            {
                if (File.Exists(FilePath)) File.Delete(FilePath);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"删除翻译缓存文件失败，改为写入空缓存: {ex.Message}");
                await SaveLockedAsync(ct).ConfigureAwait(false);
            }
            AppLog.Info($"已清空翻译缓存: 移除 {removed} 条, 文件={FilePath}");
            return removed;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EnsureLoadedLockedAsync(CancellationToken ct)
    {
        if (_loaded) return;
        _loaded = true;
        _entries.Clear();

        try
        {
            if (!File.Exists(FilePath)) return;
            var json = await File.ReadAllTextAsync(FilePath, ct).ConfigureAwait(false);
            var data = JsonSerializer.Deserialize<Dictionary<string, TranslationCacheEntry>>(json, JsonOptions);
            if (data is null) return;

            foreach (var kv in data)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value is null || string.IsNullOrWhiteSpace(kv.Value.TranslatedBody))
                    continue;
                _entries[kv.Key] = kv.Value;
            }
            AppLog.Info($"已加载翻译缓存 {_entries.Count} 条: {FilePath}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLog.Warn($"读取翻译缓存失败，已忽略损坏缓存: {ex.Message}");
            _entries.Clear();
            try
            {
                if (File.Exists(FilePath))
                    File.Move(FilePath, FilePath + ".broken." + DateTime.Now.ToString("yyyyMMddHHmmss"), overwrite: true);
            }
            catch { /* ignore */ }
        }
    }

    private async Task SaveLockedAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var json = JsonSerializer.Serialize(_entries, JsonOptions);
        var temp = FilePath + ".tmp";
        await File.WriteAllTextAsync(temp, json, ct).ConfigureAwait(false);
        File.Move(temp, FilePath, overwrite: true);
    }
}
