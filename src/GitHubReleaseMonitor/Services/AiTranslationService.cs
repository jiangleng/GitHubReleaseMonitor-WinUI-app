using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using GitHubReleaseMonitor.Models;

namespace GitHubReleaseMonitor.Services;

/// <summary>
/// 基于 OpenAI 兼容 Chat Completions 接口的更新说明翻译服务。
/// 支持 OpenAI / DeepSeek / 通义千问 / 智谱 / Moonshot / 硅基流动 / 本地 Ollama 等服务。
/// </summary>
public sealed class AiTranslationService
{
    private const int MaxChunkChars = 7000;
    private const int MaxTotalChars = 42000;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(120) };

    public static bool IsValidEndpoint(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return false;
        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri)) return false;
        return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
    }

    /// <summary>翻译 Markdown 更新说明。失败时抛出带中文说明的 InvalidOperationException。</summary>
    public async Task<string> TranslateAsync(
        string markdown,
        AppSettings settings,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(markdown)) throw new InvalidOperationException("没有可翻译的更新说明。");
        if (!settings.AiEnabled) throw new InvalidOperationException("未启用 AI 翻译，请先在“AI 模型配置”中启用并保存。");
        if (!IsValidEndpoint(settings.AiBaseUrl)) throw new InvalidOperationException("API Base URL 无效，请填写 http/https 开头的地址。");
        if (string.IsNullOrWhiteSpace(settings.AiModel)) throw new InvalidOperationException("未填写模型名称，请先在“AI 模型配置”中设置模型。");
        if (markdown.Length > MaxTotalChars)
            throw new InvalidOperationException($"更新说明过长（{markdown.Length} 字符），超过单次翻译上限 {MaxTotalChars} 字符，请打开 Release 页面查看。");

        var target = string.IsNullOrWhiteSpace(settings.AiTargetLanguage) ? "简体中文" : settings.AiTargetLanguage.Trim();
        var systemPrompt =
            $"你是专业的技术文档翻译助手。请把用户提供的 GitHub Release 更新说明翻译成{target}。\n" +
            "要求：\n" +
            "1. 完整保留 Markdown 结构（标题、列表、代码块、表格、链接、HTML 标签等），不要增删条目；\n" +
            "2. 代码、命令、文件路径、URL、版本号、产品名和作者名保持原样，不要翻译；\n" +
            "3. 不要添加原文没有的内容；只输出译文本身，不要输出解释、前言或代码围栏。";

        var chunks = SplitChunks(markdown);
        var results = new List<string>(chunks.Count);
        for (var i = 0; i < chunks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (chunks.Count > 1) progress?.Report($"正在翻译第 {i + 1}/{chunks.Count} 段...");
            var translated = await RequestChatAsync(settings, systemPrompt, chunks[i], ct).ConfigureAwait(false);
            results.Add(translated.Trim());
        }

        return string.Join("\n\n", results);
    }

    /// <summary>用一句极短的对话测试配置是否可用，返回模型回复。</summary>
    public async Task<string> TestAsync(AppSettings settings, CancellationToken ct)
    {
        if (!IsValidEndpoint(settings.AiBaseUrl)) throw new InvalidOperationException("API Base URL 无效，请填写 http/https 开头的地址。");
        if (string.IsNullOrWhiteSpace(settings.AiModel)) throw new InvalidOperationException("未填写模型名称。");
        var reply = await RequestChatAsync(settings, "你是一个连通性测试助手，只需简短回复。", "请回复：OK", ct).ConfigureAwait(false);
        return reply.Trim();
    }

    /// <summary>调用 {BaseUrl}/models 获取接口当前可用的模型 ID 列表（OpenAI 兼容格式：data[].id）。</summary>
    public async Task<IReadOnlyList<string>> FetchModelsAsync(AppSettings settings, CancellationToken ct)
    {
        if (!IsValidEndpoint(settings.AiBaseUrl))
            throw new InvalidOperationException("API Base URL 无效，请填写 http/https 开头的地址。");

        var endpoint = BuildModelsEndpoint(settings.AiBaseUrl);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        if (!string.IsNullOrWhiteSpace(settings.AiApiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.AiApiKey.Trim());

        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("检测模型超时（120 秒），请检查网络或接口地址，或稍后重试。");
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"无法连接 AI 服务：{ex.Message}");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(DescribeHttpError(response.StatusCode, body));

            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                JsonElement list;
                if (root.ValueKind == JsonValueKind.Array)
                    list = root;
                else if (root.ValueKind == JsonValueKind.Object &&
                         root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                    list = data;
                else if (root.ValueKind == JsonValueKind.Object &&
                         root.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
                    list = models;
                else
                    throw new InvalidOperationException("AI 服务返回格式不符合 /models 规范（缺少 data 数组）。");

                var ids = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var el in list.EnumerateArray())
                {
                    string? id = null;
                    if (el.ValueKind == JsonValueKind.String)
                        id = el.GetString();
                    else if (el.ValueKind == JsonValueKind.Object)
                    {
                        if (el.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                            id = idEl.GetString();
                        else if (el.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                            id = nameEl.GetString();
                    }

                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        var trimmed = id.Trim();
                        if (seen.Add(trimmed)) ids.Add(trimmed);
                    }
                }

                if (ids.Count == 0)
                    throw new InvalidOperationException("接口未返回任何可用模型，请检查 API Key 权限或模型列表。");

                return ids;
            }
            catch (JsonException)
            {
                throw new InvalidOperationException("AI 服务返回的不是有效 JSON，无法解析模型列表。");
            }
        }
    }

    private static async Task<string> RequestChatAsync(
        AppSettings settings,
        string systemPrompt,
        string userContent,
        CancellationToken ct)
    {
        var endpoint = BuildEndpoint(settings.AiBaseUrl);
        var payload = new
        {
            model = settings.AiModel.Trim(),
            messages = new[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userContent },
            },
            temperature = 0.2,
            stream = false,
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (!string.IsNullOrWhiteSpace(settings.AiApiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.AiApiKey.Trim());
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("请求超时（120 秒），请检查网络或接口地址，或稍后重试。");
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"无法连接 AI 服务：{ex.Message}");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(DescribeHttpError(response.StatusCode, body));

            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
                {
                    var message = err.TryGetProperty("message", out var m) ? m.GetString() : err.ToString();
                    throw new InvalidOperationException($"AI 服务返回错误：{message}");
                }

                if (!root.TryGetProperty("choices", out var choices) ||
                    choices.ValueKind != JsonValueKind.Array ||
                    choices.GetArrayLength() == 0)
                    throw new InvalidOperationException("AI 服务返回格式不符合 OpenAI Chat Completions 规范（缺少 choices）。");

                var messageEl = choices[0].TryGetProperty("message", out var msgEl) ? msgEl : default;
                var content = messageEl.ValueKind == JsonValueKind.Object && messageEl.TryGetProperty("content", out var contentEl)
                    ? contentEl.GetString()
                    : null;

                if (string.IsNullOrWhiteSpace(content))
                    throw new InvalidOperationException("AI 服务返回了空内容，请检查模型名称是否正确或稍后重试。");

                return StripOuterCodeFence(content.Trim());
            }
            catch (JsonException)
            {
                throw new InvalidOperationException("AI 服务返回的内容不是有效 JSON，请检查 API Base URL 是否为 OpenAI 兼容接口。");
            }
        }
    }

    private static string BuildEndpoint(string baseUrl)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        return trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : trimmed + "/chat/completions";
    }

    private static string BuildModelsEndpoint(string baseUrl)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^"/chat/completions".Length];
        return trimmed.EndsWith("/models", StringComparison.OrdinalIgnoreCase) ? trimmed : trimmed + "/models";
    }

    private static string DescribeHttpError(System.Net.HttpStatusCode status, string responseBody)
    {
        var detail = ExtractErrorMessage(responseBody);
        var code = (int)status;
        var hint = code switch
        {
            400 => "请求被拒绝，请检查模型名称或请求参数",
            401 => "API Key 无效或未填写",
            403 => "没有访问权限，请检查 API Key 或模型权限",
            404 => "接口地址或模型不存在，请检查 API Base URL 与模型名称",
            429 => "请求过于频繁或额度不足，请稍后重试",
            >= 500 => "AI 服务端暂时不可用，请稍后重试",
            _ => "请求失败",
        };
        return string.IsNullOrWhiteSpace(detail)
            ? $"AI 服务返回 HTTP {code}：{hint}。"
            : $"AI 服务返回 HTTP {code}：{hint}（{detail}）";
    }

    private static string ExtractErrorMessage(string responseBody)
    {
        var text = responseBody.Trim();
        if (text.Length == 0) return "";
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var msg))
                    text = msg.GetString() ?? text;
                else if (err.ValueKind == JsonValueKind.String)
                    text = err.GetString() ?? text;
            }
        }
        catch (JsonException)
        {
            // 非 JSON 错误响应（如网关返回 HTML）：去掉标签并压缩空白后截断展示
            if (text.StartsWith('<'))
            {
                text = System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(text, "<[^>]+>", " "));
                text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
            }
        }
        return text.Length > 300 ? text[..300] + "…" : text;
    }

    private static string StripOuterCodeFence(string text)
    {
        if (!text.StartsWith("```", StringComparison.Ordinal)) return text;
        var firstNewline = text.IndexOf('\n');
        if (firstNewline < 0) return text;
        var lastFence = text.LastIndexOf("```", StringComparison.Ordinal);
        if (lastFence <= firstNewline) return text;
        return text[(firstNewline + 1)..lastFence].Trim();
    }

    /// <summary>按行切分长文本，每段不超过 MaxChunkChars，尽量保持 Markdown 段落完整。</summary>
    private static List<string> SplitChunks(string markdown)
    {
        var normalized = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
        if (normalized.Length <= MaxChunkChars) return new List<string> { normalized };

        var chunks = new List<string>();
        var sb = new StringBuilder();
        foreach (var line in normalized.Split('\n'))
        {
            if (sb.Length > 0 && sb.Length + line.Length + 1 > MaxChunkChars)
            {
                chunks.Add(sb.ToString());
                sb.Clear();
            }

            if (line.Length > MaxChunkChars)
            {
                if (sb.Length > 0)
                {
                    chunks.Add(sb.ToString());
                    sb.Clear();
                }
                for (var i = 0; i < line.Length; i += MaxChunkChars)
                    chunks.Add(line.Substring(i, Math.Min(MaxChunkChars, line.Length - i)));
                continue;
            }

            if (sb.Length > 0) sb.Append('\n');
            sb.Append(line);
        }

        if (sb.Length > 0) chunks.Add(sb.ToString());
        return chunks;
    }
}
