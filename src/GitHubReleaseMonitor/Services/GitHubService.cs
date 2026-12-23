using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using GitHubReleaseMonitor.Models;

namespace GitHubReleaseMonitor.Services;

public sealed class GitHubRateLimit
{
    public int? Remaining { get; init; }
    public int? Limit { get; init; }
    public DateTimeOffset? ResetAt { get; init; }
}

public sealed class ReleaseFetchResult
{
    public ReleaseSnapshot? Release { get; init; }

    /// <summary>服务端返回 304，缓存仍然有效（沿用本地缓存）。</summary>
    public bool NotModified { get; init; }

    public string? ETag { get; init; }

    public string? LastModified { get; init; }

    public string? Error { get; init; }

    /// <summary>本次响应头中的 GitHub API 配额信息（若返回）。</summary>
    public GitHubRateLimit? RateLimit { get; init; }

    public bool Success => Error is null;
}

/// <summary>
/// GitHub Releases API 客户端。
/// 文档：https://docs.github.com/rest/releases/releases
/// </summary>
/// <summary>GitHub 仓库搜索结果中的一项。</summary>
public sealed class RepoSearchItem
{
    public string Owner { get; init; } = "";
    public string Repo { get; init; } = "";
    public string FullName => $"{Owner}/{Repo}";
    public int Stargazers { get; init; }
    public bool Fork { get; init; }
    public bool Archived { get; init; }
    public DateTimeOffset? PushedAt { get; init; }
    public string Description { get; init; } = "";
}

/// <summary>GitHub 仓库搜索响应。</summary>
public sealed class RepoSearchResponse
{
    public List<RepoSearchItem> Items { get; init; } = new();
    public string? Error { get; init; }
}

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

    private const int MaxAttempts = 3;

    private static string BuildUrl(string? apiBaseUrl, string relativePath)
    {
        var baseUrl = (apiBaseUrl ?? "").Trim().TrimEnd('/');
        if (baseUrl.Length == 0 ||
            !Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            baseUrl = "https://api.github.com";
        }
        return $"{baseUrl}/{relativePath}";
    }

    private static bool IsRetryable(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests
            or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        if (response.Headers.RetryAfter is { } retryAfter)
        {
            var seconds = retryAfter.Delta?.TotalSeconds ?? retryAfter.Date?.Subtract(DateTimeOffset.UtcNow).TotalSeconds;
            if (seconds is > 0)
                return TimeSpan.FromMilliseconds(Math.Min(seconds.Value, 5) * 1000);
        }
        return TimeSpan.FromMilliseconds(600 * attempt);
    }

    /// <summary>发送 GitHub 请求；对 429/5xx/超时/网络错误最多重试 3 次（指数退避，尊重 Retry-After）。</summary>
    private async Task<(HttpResponseMessage? Response, string? Error)> SendWithRetryAsync(
        Func<HttpRequestMessage> requestFactory,
        CancellationToken ct,
        bool search,
        string description)
    {
        string? lastError = null;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            HttpRequestMessage? request = null;
            try
            {
                request = requestFactory();
                var response = await _http
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
                request.Dispose();
                request = null;

                if (IsRetryable(response.StatusCode) && attempt < MaxAttempts)
                {
                    var delay = GetRetryDelay(response, attempt);
                    AppLog.Warn($"GitHub {description} 返回 HTTP {(int)response.StatusCode}，{delay.TotalMilliseconds:0}ms 后重试（{attempt}/{MaxAttempts}）");
                    response.Dispose();
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                    continue;
                }
                return (response, null);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                lastError = search
                    ? "GitHub 搜索超时（20 秒），请检查网络连接"
                    : "请求超时（20 秒），请检查网络连接";
                AppLog.Warn($"GitHub {description} 超时，重试（{attempt}/{MaxAttempts}）");
            }
            catch (HttpRequestException ex)
            {
                lastError = search
                    ? $"GitHub 搜索网络错误：{ex.Message}"
                    : $"网络错误：{ex.Message}";
                AppLog.Warn($"GitHub {description} 网络错误，重试（{attempt}/{MaxAttempts}）：{ex.Message}");
            }
            finally
            {
                request?.Dispose();
            }

            if (attempt < MaxAttempts)
            {
                try { await Task.Delay(TimeSpan.FromMilliseconds(600 * attempt), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* 重试间隔被取消，继续下一次 */ }
            }
        }
        return (null, lastError ?? "请求失败");
    }

    /// <summary>获取仓库最新的 Release。</summary>
    /// <param name="includePrerelease">true 时从 /releases 列表中取最新（含 Pre-release）；false 时调用 /releases/latest。</param>
    /// <param name="etag">上次响应的 ETag，作为 If-None-Match 发送，命中 304 时返回 NotModified。</param>
    /// <param name="apiBaseUrl">GitHub API 地址，默认 https://api.github.com。</param>
    /// <param name="lastModified">上次响应的 Last-Modified，作为 If-Modified-Since 发送。</param>
    public async Task<ReleaseFetchResult> FetchLatestReleaseAsync(
        string owner,
        string repo,
        bool includePrerelease,
        string? etag,
        string? token,
        CancellationToken ct = default,
        string? apiBaseUrl = null,
        string? lastModified = null)
    {
        var path = includePrerelease
            ? $"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/releases?per_page=10"
            : $"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/releases/latest";

        var url = BuildUrl(apiBaseUrl, path);
        var description = $"获取 {owner}/{repo}";

        try
        {
            var (response, sendError) = await SendWithRetryAsync(() =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrWhiteSpace(token))
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
                if (!string.IsNullOrWhiteSpace(etag))
                    request.Headers.TryAddWithoutValidation("If-None-Match", etag);
                if (!string.IsNullOrWhiteSpace(lastModified))
                    request.Headers.TryAddWithoutValidation("If-Modified-Since", lastModified);
                return request;
            }, ct, search: false, description).ConfigureAwait(false);

            if (response is null)
                return new ReleaseFetchResult { Error = sendError ?? "请求失败" };

            using (response)
            {
                var rateLimit = ReadRateLimit(response);
                var lastModifiedHeader = response.Content.Headers.LastModified?.ToString("R");
                if (string.IsNullOrWhiteSpace(lastModifiedHeader) &&
                    response.Headers.TryGetValues("Last-Modified", out var lastModifiedValues))
                    lastModifiedHeader = lastModifiedValues.FirstOrDefault();

                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    return new ReleaseFetchResult
                    {
                        NotModified = true,
                        ETag = etag,
                        LastModified = lastModifiedHeader ?? lastModified,
                        RateLimit = rateLimit,
                    };
                }

                if (!response.IsSuccessStatusCode)
                {
                    var error = DescribeHttpError(response, owner, repo);
                    AppLog.Warn($"GitHub 获取 {owner}/{repo} 失败：{error}");
                    return new ReleaseFetchResult { Error = error, RateLimit = rateLimit };
                }

                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

                ReleaseSnapshot? snapshot;
                if (includePrerelease)
                {
                    var list = await JsonSerializer.DeserializeAsync<List<GitHubReleaseDto>>(stream, JsonOptions, ct)
                        .ConfigureAwait(false);
                    var release = list?.FirstOrDefault(r => !r.Draft);
                    if (release is null)
                        return new ReleaseFetchResult { Error = "该仓库没有可用的 Release", RateLimit = rateLimit };
                    snapshot = release.ToSnapshot();
                }
                else
                {
                    var dto = await JsonSerializer.DeserializeAsync<GitHubReleaseDto>(stream, JsonOptions, ct)
                        .ConfigureAwait(false);
                    if (dto is null)
                        return new ReleaseFetchResult { Error = "GitHub 返回了空响应", RateLimit = rateLimit };
                    snapshot = dto.ToSnapshot();
                }

                return new ReleaseFetchResult
                {
                    Release = snapshot,
                    ETag = response.Headers.ETag?.ToString(),
                    LastModified = lastModifiedHeader,
                    RateLimit = rateLimit,
                };
            }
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

    /// <summary>按名称搜索 GitHub 仓库（按 Star 数降序），用于本地软件扫描的仓库匹配。</summary>
    public async Task<RepoSearchResponse> SearchRepositoriesAsync(
        string query,
        string? token,
        int limit = 5,
        CancellationToken ct = default,
        string? apiBaseUrl = null)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new RepoSearchResponse { Error = "搜索关键词为空" };

        var url = BuildUrl(apiBaseUrl, "search/repositories" +
                  $"?q={Uri.EscapeDataString(query)}&sort=stars&order=desc&per_page={Math.Clamp(limit, 1, 30)}");

        try
        {
            var (response, sendError) = await SendWithRetryAsync(() =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrWhiteSpace(token))
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
                return request;
            }, ct, search: true, description: $"搜索 {query}").ConfigureAwait(false);

            if (response is null)
                return new RepoSearchResponse { Error = sendError ?? "GitHub 搜索失败" };

            using (response)
            {
                if (!response.IsSuccessStatusCode)
                    return new RepoSearchResponse { Error = DescribeSearchHttpError(response) };

                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var dto = await JsonSerializer.DeserializeAsync<GitHubSearchDto>(stream, JsonOptions, ct)
                    .ConfigureAwait(false);
                var items = new List<RepoSearchItem>();
                if (dto?.Items is not null)
                {
                    foreach (var item in dto.Items)
                    {
                        if (string.IsNullOrWhiteSpace(item.FullName)) continue;
                        var slash = item.FullName.IndexOf('/');
                        if (slash <= 0 || slash >= item.FullName.Length - 1) continue;
                        var owner = item.FullName[..slash];
                        var repo = item.FullName[(slash + 1)..];
                        if (!IsValid(owner) || !IsValid(repo)) continue;
                        items.Add(new RepoSearchItem
                        {
                            Owner = owner,
                            Repo = repo,
                            Stargazers = item.StargazersCount,
                            Fork = item.Fork,
                            Archived = item.Archived,
                            PushedAt = item.PushedAt,
                            Description = item.Description ?? "",
                        });
                    }
                }
                return new RepoSearchResponse { Items = items };
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new RepoSearchResponse { Error = "GitHub 搜索超时（20 秒），请检查网络连接" };
        }
        catch (HttpRequestException ex)
        {
            return new RepoSearchResponse { Error = $"GitHub 搜索网络错误：{ex.Message}" };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new RepoSearchResponse { Error = $"GitHub 搜索出错：{ex.Message}" };
        }
    }

    private static string DescribeSearchHttpError(HttpResponseMessage response)
    {
        switch (response.StatusCode)
        {
            case HttpStatusCode.Forbidden:
            case HttpStatusCode.TooManyRequests:
                return "GitHub 搜索 API 速率受限（匿名每小时 10 次搜索，配置 Token 后为 30 次/分钟），请配置 Token 或稍后重试。";
            case HttpStatusCode.Unauthorized:
                return "GitHub Token 无效或已过期（HTTP 401），请到“设置”中检查。";
            case HttpStatusCode.UnprocessableEntity:
                return "GitHub 搜索查询无效（HTTP 422）。";
            default:
                return $"GitHub 搜索失败（HTTP {(int)response.StatusCode}）";
        }
    }

    private static GitHubRateLimit? ReadRateLimit(HttpResponseMessage response)
    {
        static int? ReadInt(HttpResponseMessage r, string name)
        {
            if (!r.Headers.TryGetValues(name, out var values)) return null;
            return int.TryParse(values.FirstOrDefault(), out var value) ? value : null;
        }

        var remaining = ReadInt(response, "X-RateLimit-Remaining");
        var limit = ReadInt(response, "X-RateLimit-Limit");
        DateTimeOffset? resetAt = null;
        if (response.Headers.TryGetValues("X-RateLimit-Reset", out var resetValues) &&
            long.TryParse(resetValues.FirstOrDefault(), out var unix))
        {
            try { resetAt = DateTimeOffset.FromUnixTimeSeconds(unix); }
            catch { /* 忽略非法重置时间 */ }
        }

        if (remaining is null && limit is null && resetAt is null) return null;
        return new GitHubRateLimit { Remaining = remaining, Limit = limit, ResetAt = resetAt };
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
                    Digest = a.Digest ?? "",
                })
                .ToList(),
        };
    }

    private sealed class GitHubSearchDto
    {
        [JsonPropertyName("items")] public List<GitHubSearchItemDto>? Items { get; set; }
    }

    private sealed class GitHubSearchItemDto
    {
        [JsonPropertyName("full_name")] public string? FullName { get; set; }
        [JsonPropertyName("stargazers_count")] public int StargazersCount { get; set; }
        [JsonPropertyName("fork")] public bool Fork { get; set; }
        [JsonPropertyName("archived")] public bool Archived { get; set; }
        [JsonPropertyName("pushed_at")] public DateTimeOffset? PushedAt { get; set; }
        [JsonPropertyName("description")] public string? Description { get; set; }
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
        [JsonPropertyName("digest")] public string? Digest { get; set; }
    }
}
