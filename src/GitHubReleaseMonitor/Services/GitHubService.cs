using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using GitHubReleaseMonitor.Models;

namespace GitHubReleaseMonitor.Services;

public sealed class ReleaseFetchResult
{
    public ReleaseSnapshot? Release { get; init; }

    /// <summary>服务端返回 304，缓存仍然有效（沿用本地缓存）。</summary>
    public bool NotModified { get; init; }

    public string? ETag { get; init; }

    public string? Error { get; init; }

    public bool Success => Error is null;
}

/// <summary>
/// GitHub Releases API 客户端。
/// 文档：https://docs.github.com/rest/releases/releases
/// </summary>
public sealed class GitHubService
{
    private readonly HttpClient _http;

    public GitHubService(HttpClient? http = null)
    {
        _http = http ?? CreateDefaultClient();
    }

    private static HttpClient CreateDefaultClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("GitHubReleaseMonitor-WinUI/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    private static readonly Regex NameRegex = new(@"^[A-Za-z0-9._-]+$", RegexOptions.Compiled);

    /// <summary>
    /// 解析用户输入：支持 "owner/repo"、"https://github.com/owner/repo"、带 .git 或 /releases 后缀等。
    /// </summary>
    public static bool TryParseRepo(string? input, out string owner, out string repo)
    {
        owner = "";
        repo = "";

        if (string.IsNullOrWhiteSpace(input)) return false;

        var text = input.Trim();
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
                !uri.Host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase))
                return false;

            var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 2)
            {
                owner = segments[0];
                repo = TrimRepoName(segments[1]);
            }
        }
        else
        {
            var parts = text.Replace("git@github.com:", "", StringComparison.OrdinalIgnoreCase)
                            .Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                owner = parts[0];
                repo = TrimRepoName(parts[1]);
            }
        }

        return IsValid(owner) && IsValid(repo);
    }

    private static string TrimRepoName(string name) =>
        name.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

    private static bool IsValid(string value) => value.Length > 0 && NameRegex.IsMatch(value);

    /// <summary>获取仓库最新的 Release。</summary>
    /// <param name="includePrerelease">true 时从 /releases 列表中取最新（含 Pre-release）；false 时调用 /releases/latest。</param>
    /// <param name="etag">上次响应的 ETag，作为 If-None-Match 发送，命中 304 时返回 NotModified。</param>
    public async Task<ReleaseFetchResult> FetchLatestReleaseAsync(
        string owner,
        string repo,
        bool includePrerelease,
        string? etag,
        string? token,
        CancellationToken ct = default)
    {
        var path = includePrerelease
            ? $"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/releases?per_page=10"
            : $"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/releases/latest";

        // 使用绝对地址，保证注入任意 HttpClient（未设置 BaseAddress）时也能正常请求
        var url = $"https://api.github.com/{path}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        if (!string.IsNullOrWhiteSpace(etag))
            request.Headers.TryAddWithoutValidation("If-None-Match", etag);

        try
        {
            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotModified)
                return new ReleaseFetchResult { NotModified = true, ETag = etag };

            if (!response.IsSuccessStatusCode)
                return new ReleaseFetchResult { Error = DescribeHttpError(response, owner, repo) };

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

            ReleaseSnapshot? snapshot;
            if (includePrerelease)
            {
                var list = await JsonSerializer.DeserializeAsync<List<GitHubReleaseDto>>(stream, JsonOptions, ct)
                    .ConfigureAwait(false);
                var release = list?.FirstOrDefault(r => !r.Draft);
                if (release is null)
                    return new ReleaseFetchResult { Error = "该仓库没有可用的 Release" };
                snapshot = release.ToSnapshot();
            }
            else
            {
                var dto = await JsonSerializer.DeserializeAsync<GitHubReleaseDto>(stream, JsonOptions, ct)
                    .ConfigureAwait(false);
                if (dto is null)
                    return new ReleaseFetchResult { Error = "GitHub 返回了空响应" };
                snapshot = dto.ToSnapshot();
            }

            return new ReleaseFetchResult
            {
                Release = snapshot,
                ETag = response.Headers.ETag?.ToString(),
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ReleaseFetchResult { Error = "请求超时（20 秒），请检查网络连接" };
        }
        catch (HttpRequestException ex)
        {
            return new ReleaseFetchResult { Error = $"网络错误：{ex.Message}" };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new ReleaseFetchResult { Error = $"请求出错：{ex.Message}" };
        }
    }

    private static string DescribeHttpError(HttpResponseMessage response, string owner, string repo)
    {
        switch (response.StatusCode)
        {
            case HttpStatusCode.NotFound:
                return $"未找到仓库 {owner}/{repo}，或该仓库尚无 Release（HTTP 404）。私有仓库需要配置 Token。";

            case HttpStatusCode.Unauthorized:
                return "GitHub Token 无效或已过期（HTTP 401），请到“设置”中检查。";

            case HttpStatusCode.Forbidden:
                if (response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) &&
                    remaining.FirstOrDefault() == "0")
                {
                    var reset = "";
                    if (response.Headers.TryGetValues("X-RateLimit-Reset", out var resetValues) &&
                        long.TryParse(resetValues.FirstOrDefault(), out var unix))
                    {
                        reset = $"，配额重置时间 {DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime():HH:mm}";
                    }
                    return $"GitHub API 速率受限（匿名每小时 60 次）：请在“设置”中配置 Token 或稍后重试{reset}。";
                }
                return "GitHub 拒绝访问（HTTP 403），可能触发了速率限制。";

            default:
                return $"请求失败（HTTP {(int)response.StatusCode}）";
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    // ── GitHub API DTO ────────────────────────────────────────────────

    private sealed class GitHubReleaseDto
    {
        [JsonPropertyName("tag_name")] public string? TagName { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("html_url")] public string? HtmlUrl { get; set; }
        [JsonPropertyName("body")] public string? Body { get; set; }
        [JsonPropertyName("published_at")] public DateTimeOffset? PublishedAt { get; set; }
        [JsonPropertyName("created_at")] public DateTimeOffset? CreatedAt { get; set; }
        [JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
        [JsonPropertyName("draft")] public bool Draft { get; set; }
        [JsonPropertyName("author")] public GitHubAuthorDto? Author { get; set; }
        [JsonPropertyName("assets")] public List<GitHubAssetDto>? Assets { get; set; }

        public ReleaseSnapshot ToSnapshot() => new()
        {
            TagName = TagName ?? "",
            Name = Name ?? "",
            HtmlUrl = HtmlUrl ?? "",
            Body = Body ?? "",
            AuthorLogin = Author?.Login ?? "",
            PublishedAt = PublishedAt ?? CreatedAt ?? default,
            IsPrerelease = Prerelease,
            Assets = (Assets ?? new List<GitHubAssetDto>())
                .Select(a => new ReleaseAsset
                {
                    Name = a.Name ?? "",
                    Size = a.Size,
                    DownloadCount = a.DownloadCount,
                    UpdatedAt = a.UpdatedAt ?? default,
                    BrowserDownloadUrl = a.BrowserDownloadUrl ?? "",
                })
                .ToList(),
        };
    }

    private sealed class GitHubAuthorDto
    {
        [JsonPropertyName("login")] public string? Login { get; set; }
    }

    private sealed class GitHubAssetDto
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("size")] public long Size { get; set; }
        [JsonPropertyName("download_count")] public int DownloadCount { get; set; }
        [JsonPropertyName("updated_at")] public DateTimeOffset? UpdatedAt { get; set; }
        [JsonPropertyName("browser_download_url")] public string? BrowserDownloadUrl { get; set; }
    }
}
