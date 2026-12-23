using System.Buffers;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace GitHubReleaseMonitor.Services;

/// <summary>下载进度：TotalBytes 为 null 表示服务器未返回 Content-Length。</summary>
public sealed record DownloadProgress(long BytesReceived, long? TotalBytes)
{
    /// <summary>0~100；总大小未知时返回 null。</summary>
    public double? Percent => TotalBytes is > 0
        ? Math.Clamp(BytesReceived * 100.0 / TotalBytes.Value, 0, 100)
        : null;
}

public sealed class DownloadResult
{
    public string? FilePath { get; init; }
    public string? Error { get; init; }
    public bool Canceled { get; init; }
    public bool Success => FilePath is not null;
}

/// <summary>
/// 附件下载器：把 Release 附件下载到“下载\GitHubReleaseMonitor\&lt;owner&gt;_&lt;repo&gt;\&lt;tag&gt;\&lt;文件名&gt;”。
/// 先写入 .part 临时文件，完成后再改名，避免留下不完整文件。
/// </summary>
public sealed class AssetDownloader
{
    private static readonly Regex InvalidCharsRegex = new(@"[<>:""/\\|?*\x00-\x1F]", RegexOptions.Compiled);

    private readonly HttpClient _http;

    public AssetDownloader(HttpClient? http = null)
    {
        _http = http ?? CreateClient();
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        // 下载不设总超时，由 CancellationToken 控制取消
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>下载根目录：&lt;用户目录&gt;\Downloads\GitHubReleaseMonitor。</summary>
    public static string DownloadRoot
    {
        get
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(profile))
                profile = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var downloads = Path.Combine(profile, "Downloads");
            return Path.Combine(downloads, "GitHubReleaseMonitor");
        }
    }

    /// <summary>安全化路径片段：去掉非法字符并限制长度。</summary>
    public static string SanitizeSegment(string? value, string fallback = "download")
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;

        var cleaned = InvalidCharsRegex.Replace(value, "_").Trim().TrimEnd('.');
        if (cleaned.Length > 80) cleaned = cleaned[..80].TrimEnd('.', ' ');
        if (cleaned.Length == 0 || cleaned is "." or "..") return fallback;
        return cleaned;
    }

    /// <summary>计算下载目标路径：下载根目录 / owner_repo / tag / 文件名。</summary>
    public static string BuildTargetPath(string owner, string repo, string tag, string fileName)
    {
        var repoFolder = SanitizeSegment($"{owner}_{repo}", "repository");
        var tagFolder = SanitizeSegment(tag, "release");
        var file = SanitizeSegment(fileName, "asset");
        return Path.Combine(DownloadRoot, repoFolder, tagFolder, file);
    }

    /// <summary>下载一个附件（覆盖同名旧文件；失败/取消时清理临时文件）。</summary>
    /// <param name="expectedSha256">可选的预期 SHA-256（支持 "sha256:..." 格式），提供时在下载完成后校验。</param>
    public async Task<DownloadResult> DownloadAsync(
        string url,
        string owner,
        string repo,
        string tag,
        string fileName,
        string? token,
        IProgress<DownloadProgress>? progress,
        CancellationToken ct = default,
        string? expectedSha256 = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new DownloadResult { Error = "下载地址无效" };
        }

        var targetPath = BuildTargetPath(owner, repo, tag, fileName);
        var tempPath = targetPath + ".part";

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("GitHubReleaseMonitor-WinUI/1.0");
            // 仅对 GitHub 主站/API 附带 Token；跳转到 objects.githubusercontent.com 时由 HttpHandler 自动剥离
            if (!string.IsNullOrWhiteSpace(token) &&
                (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
                 uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase)))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
            }

            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                return new DownloadResult { Error = DescribeHttpError(response) };

            var total = response.Content.Headers.ContentLength;
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using (var file = new FileStream(
                tempPath, FileMode.Create, FileAccess.Write, FileShare.None,
                bufferSize: 81920, useAsync: true))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(81920);
                try
                {
                    long received = 0;
                    long lastReport = 0;
                    int read;
                    while ((read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                    {
                        await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        hasher.AppendData(buffer, 0, read);
                        received += read;

                        var now = Environment.TickCount64;
                        if (now - lastReport >= 150)
                        {
                            lastReport = now;
                            progress?.Report(new DownloadProgress(received, total));
                        }
                    }

                    progress?.Report(new DownloadProgress(received, total ?? received));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            var normalizedExpected = NormalizeSha256(expectedSha256);
            if (normalizedExpected is not null)
            {
                var actual = Convert.ToHexString(hasher.GetHashAndReset());
                if (!string.Equals(actual, normalizedExpected, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(tempPath);
                    AppLog.Error($"附件 {fileName} SHA-256 校验失败：期望 {normalizedExpected}，实际 {actual}");
                    return new DownloadResult { Error = "文件 SHA-256 校验失败：下载内容与 GitHub 提供的摘要不一致，已删除临时文件。" };
                }
                AppLog.Info($"附件 {fileName} SHA-256 校验通过：{actual}");
            }

            File.Move(tempPath, targetPath, overwrite: true);
            return new DownloadResult { FilePath = targetPath };
        }
        catch (OperationCanceledException)
        {
            TryDelete(tempPath);
            return new DownloadResult { Canceled = true };
        }
        catch (HttpRequestException ex)
        {
            TryDelete(tempPath);
            return new DownloadResult { Error = $"网络错误：{ex.Message}" };
        }
        catch (IOException ex)
        {
            TryDelete(tempPath);
            return new DownloadResult { Error = $"写入文件失败：{ex.Message}" };
        }
        catch (UnauthorizedAccessException ex)
        {
            TryDelete(tempPath);
            return new DownloadResult { Error = $"没有写入下载目录的权限：{ex.Message}" };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            TryDelete(tempPath);
            return new DownloadResult { Error = $"下载出错：{ex.Message}" };
        }
    }

    private static string? NormalizeSha256(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest)) return null;
        var value = digest.Trim();
        if (value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            value = value["sha256:".Length..].Trim();
        if (value.Length != 64 || !value.All(Uri.IsHexDigit)) return null;
        return value.ToLowerInvariant();
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 忽略清理失败
        }
    }

    private static string DescribeHttpError(HttpResponseMessage response)
    {
        return response.StatusCode switch
        {
            HttpStatusCode.NotFound => "下载地址不存在或该附件已被删除（HTTP 404）",
            HttpStatusCode.Unauthorized => "需要 GitHub 登录授权（HTTP 401），请检查“设置”中的 Token",
            HttpStatusCode.Forbidden => "GitHub 拒绝下载（HTTP 403），可能是私有仓库需要 Token 或下载配额受限",
            HttpStatusCode.TooManyRequests => "下载请求过于频繁（HTTP 429），请稍后重试",
            _ => $"下载失败（HTTP {(int)response.StatusCode}）",
        };
    }
}
