using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GitHubReleaseMonitor.Models;

namespace GitHubReleaseMonitor.Services;

/// <summary>流式翻译过程中推送给 UI 的实时快照。</summary>
public sealed record TranslationPartial(
    string PartialText,
    int CompletedChunks,
    int TotalChunks,
    int ReceivedChars);

/// <summary>
/// 基于 OpenAI 兼容 Chat Completions 接口的更新说明翻译服务。
/// 支持 OpenAI / DeepSeek / 通义千问 / 智谱 / Moonshot / 硅基流动 / 本地 Ollama 等服务。
/// 长说明按行切分后并行翻译（最多 3 段并发），并优先使用 SSE 流式返回以尽快展示内容。
/// </summary>
public sealed class AiTranslationService
{
    private const int MaxChunkChars = 7000;
    private const int MaxTotalChars = 42000;
    private const int RequestTimeoutSeconds = 120;
    private const int StreamTimeoutSeconds = 300;
    private const int StreamReportThrottleMs = 250;

    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    public static bool IsValidEndpoint(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return false;
        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri)) return false;
        return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
    }

    /// <summary>统一目标语言的空值默认值，确保缓存键与服务端提示词一致。</summary>
    public static string ResolveTargetLanguage(AppSettings settings) =>
        string.IsNullOrWhiteSpace(settings.AiTargetLanguage) ? "简体中文" : settings.AiTargetLanguage.Trim();

    /// <summary>
    /// 计算翻译配置指纹（模型、目标语言、接口地址、自定义要求、术语表）。
    /// 用于译文缓存校验：提示词或模型变化时自动失效，不包含 API Key。
    /// </summary>
    public static string BuildConfigFingerprint(AppSettings settings)
    {
        if (settings is null) return "";
        var raw = string.Join("\u001f", new[]
        {
            "translation-prompt-v2",
            (settings.AiModel ?? "").Trim(),
            ResolveTargetLanguage(settings),
            (settings.AiBaseUrl ?? "").Trim().TrimEnd('/').ToLowerInvariant(),
            (settings.AiCustomPrompt ?? "").Trim(),
            (settings.AiGlossary ?? "").Trim(),
            MaxChunkChars.ToString(),
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    /// <summary>
    /// 翻译 Markdown 更新说明：分段并行 + SSE 流式增量回调。失败时抛出带中文说明的 InvalidOperationException。
    /// <paramref name="partial"/> 会以约 250ms 的节流频率报告当前已收到的译文快照（UI 线程安全由 Progress 保证）。
    /// </summary>
    public async Task<string> TranslateAsync(
        string markdown,
        AppSettings settings,
        IProgress<string>? progress,
        IProgress<TranslationPartial>? partial,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(markdown)) throw new InvalidOperationException("没有可翻译的更新说明。");
        if (!settings.AiEnabled) throw new InvalidOperationException("未启用 AI 翻译，请先在“AI 模型配置”中启用并保存。");
        if (!IsValidEndpoint(settings.AiBaseUrl)) throw new InvalidOperationException("API Base URL 无效，请填写 http/https 开头的地址。");
        if (string.IsNullOrWhiteSpace(settings.AiModel)) throw new InvalidOperationException("未填写模型名称，请先在“AI 模型配置”中设置模型。");
        if (markdown.Length > MaxTotalChars)
            throw new InvalidOperationException($"更新说明过长（{markdown.Length} 字符），超过单次翻译上限 {MaxTotalChars} 字符，请打开 Release 页面查看。");

        var target = ResolveTargetLanguage(settings);
        var model = settings.AiModel.Trim();
        var systemPrompt =
            $"你是专业的技术文档翻译助手。请把用户提供的 GitHub Release 更新说明翻译成{target}。\n" +
            "要求：\n" +
            "1. 完整保留 Markdown 结构（标题、列表、代码块、表格、链接、HTML 标签等），不要增删条目；\n" +
            "2. 代码、命令、文件路径、URL、版本号、产品名和作者名保持原样，不要翻译；\n" +
            "3. 不要添加原文没有的内容；只输出译文本身，不要输出解释、前言或代码围栏。";
        var customPrompt = (settings.AiCustomPrompt ?? "").Trim();
        var glossary = (settings.AiGlossary ?? "").Trim();
        var ruleIndex = 4;
        if (customPrompt.Length > 0)
        {
            systemPrompt += $"\n{ruleIndex++}. 用户附加要求（必须遵守）：\n" + customPrompt;
        }
        if (glossary.Length > 0)
        {
            systemPrompt += $"\n{ruleIndex++}. 术语表（以下术语必须严格按指定译法翻译，原文=译文，每行一条）：\n" + glossary;
        }

        var chunks = SplitChunks(markdown);
        var results = new string[chunks.Count];
        var buffers = new StringBuilder[chunks.Count];
        for (var i = 0; i < buffers.Length; i++) buffers[i] = new StringBuilder();

        var sync = new object();
        var completedChunks = 0;
        long lastPartialTick = 0;
        var maxConcurrency = Math.Clamp(settings.AiMaxConcurrency <= 0 ? 3 : settings.AiMaxConcurrency, 1, 6);
        var concurrency = Math.Min(maxConcurrency, chunks.Count);
        var stopwatch = Stopwatch.StartNew();

        AppLog.Info($"AI 翻译开始: chars={markdown.Length}, chunks={chunks.Count}, concurrency={concurrency}, model={model}, target={target}, endpoint={SafeEndpoint(settings.AiBaseUrl)}, customPromptChars={customPrompt.Length}, glossaryChars={glossary.Length}");

        void ReportPartial(bool force)
        {
            if (partial is null) return;
            string snapshot;
            int received;
            int completed;
            lock (sync)
            {
                var now = Environment.TickCount64;
                if (!force && now - lastPartialTick < StreamReportThrottleMs) return;
                lastPartialTick = now;
                received = 0;
                for (var i = 0; i < buffers.Length; i++) received += buffers[i].Length;
                completed = completedChunks;
                snapshot = BuildPartialSnapshot(buffers);
            }
            partial.Report(new TranslationPartial(snapshot, completed, chunks.Count, received));
        }

        void OnDelta(int index, string delta)
        {
            if (string.IsNullOrEmpty(delta)) return;
            lock (sync)
            {
                buffers[index].Append(delta);
            }
            ReportPartial(force: false);
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Exception? firstError = null;
        using var semaphore = new SemaphoreSlim(concurrency, concurrency);

        async Task RunChunkAsync(int index)
        {
            var acquired = false;
            try
            {
                await semaphore.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                acquired = true;
                linkedCts.Token.ThrowIfCancellationRequested();

                if (index == 0)
                    progress?.Report(chunks.Count > 1
                        ? $"正在并行翻译 {chunks.Count} 段（并发 {concurrency}，模型 {model}）..."
                        : $"正在翻译更新说明（流式，模型 {model}）...");

                // 单段失败（超时/网络/5xx/空响应等瞬态错误）最多重试 2 次；重试前清空该段已接收的半截内容
                const int maxChunkAttempts = 3;
                string raw = "";
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        lock (sync) { buffers[index].Clear(); }
                        ReportPartial(force: true);
                        raw = await RequestChatStreamingAsync(
                            settings, systemPrompt, chunks[index], index, chunks.Count,
                            delta => OnDelta(index, delta), linkedCts.Token).ConfigureAwait(false);
                        break;
                    }
                    catch (Exception ex) when (attempt < maxChunkAttempts && !linkedCts.IsCancellationRequested &&
                                               IsRetryableTranslationError(ex))
                    {
                        var delay = TimeSpan.FromMilliseconds(700 * attempt);
                        AppLog.Warn($"AI 分段翻译失败，{delay.TotalMilliseconds:0}ms 后重试（第 {index + 1}/{chunks.Count} 段，第 {attempt}/{maxChunkAttempts - 1} 次重试）：{ex.Message}");
                        progress?.Report($"第 {index + 1}/{chunks.Count} 段翻译失败，{delay.TotalSeconds:0.0}s 后重试（第 {attempt} 次）…");
                        await Task.Delay(delay, linkedCts.Token).ConfigureAwait(false);
                    }
                }

                var cleaned = StripOuterCodeFence(raw.Trim());
                results[index] = cleaned;
                int done;
                lock (sync)
                {
                    buffers[index].Clear();
                    buffers[index].Append(cleaned);
                    completedChunks++;
                    done = completedChunks;
                }

                progress?.Report(chunks.Count > 1
                    ? $"正在翻译更新说明: 已完成 {done}/{chunks.Count} 段（模型 {model}）..."
                    : $"正在翻译更新说明（模型 {model}）...");
                ReportPartial(force: true);
            }
            catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
            {
                // 用户取消或其它分段失败，由下方统一抛出
            }
            catch (Exception ex)
            {
                lock (sync)
                {
                    firstError ??= ex;
                }
                try { linkedCts.Cancel(); } catch (ObjectDisposedException) { }
            }
            finally
            {
                if (acquired) semaphore.Release();
            }
        }

        var tasks = new Task[chunks.Count];
        for (var i = 0; i < chunks.Count; i++)
        {
            var index = i;
            tasks[i] = RunChunkAsync(index);
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);

        if (ct.IsCancellationRequested)
            throw new OperationCanceledException("已取消翻译。", ct);
        if (firstError is not null)
            ExceptionDispatchInfo.Capture(firstError).Throw();

        var translatedAll = string.Join("\n\n", results);
        AppLog.Info($"AI 翻译完成: chunks={chunks.Count}, elapsed={stopwatch.ElapsedMilliseconds}ms, outputChars={translatedAll.Length}, model={model}");
        return translatedAll;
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

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(RequestTimeoutSeconds));
        var token = timeoutCts.Token;

        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"检测模型超时（{RequestTimeoutSeconds} 秒），请检查网络或接口地址，或稍后重试。");
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"无法连接 AI 服务：{ex.Message}");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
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

    /// <summary>非流式请求（测试连接使用），120 秒超时。</summary>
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

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(RequestTimeoutSeconds));
        var token = timeoutCts.Token;

        try
        {
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(DescribeHttpError(response.StatusCode, body));
            return ParseChatContent(body);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"请求超时（{RequestTimeoutSeconds} 秒），请检查网络或接口地址，或稍后重试。");
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"无法连接 AI 服务：{ex.Message}");
        }
    }

    /// <summary>
    /// 流式请求单个分段：POST stream=true，按 SSE 解析 choices[0].delta.content 并实时回调；
    /// 若服务端忽略 stream 参数返回普通 JSON，则自动回退为整段解析。每个分段独立 300 秒超时。
    /// </summary>
    private static async Task<string> RequestChatStreamingAsync(
        AppSettings settings,
        string systemPrompt,
        string userContent,
        int chunkIndex,
        int chunkCount,
        Action<string> onDelta,
        CancellationToken ct)
    {
        var endpoint = BuildEndpoint(settings.AiBaseUrl);
        var model = settings.AiModel.Trim();
        var payload = new
        {
            model,
            messages = new[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userContent },
            },
            temperature = 0.2,
            stream = true,
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (!string.IsNullOrWhiteSpace(settings.AiApiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.AiApiKey.Trim());
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(StreamTimeoutSeconds));
        var token = timeoutCts.Token;

        var stopwatch = Stopwatch.StartNew();
        long firstTokenMs = -1;
        long? completionTokens = null;
        long? promptTokens = null;
        long reasoningChars = 0;
        var finishReason = "";
        var chunkLabel = $"{chunkIndex + 1}/{chunkCount}";

        AppLog.Info($"AI 分段请求开始: {chunkLabel}, chars={userContent.Length}, model={model}, endpoint={SafeEndpoint(endpoint)}, stream=true, timeout={StreamTimeoutSeconds}s");

        try
        {
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                var description = DescribeHttpError(response.StatusCode, errorBody);
                AppLog.Warn($"AI 分段请求失败: {chunkLabel}, HTTP {(int)response.StatusCode}, elapsed={stopwatch.ElapsedMilliseconds}ms, error={description}");
                throw new InvalidOperationException(description);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var content = new StringBuilder();
            var rawFallback = new StringBuilder();
            var sseMode = false;
            var sawNonEmptyLine = false;

            void AppendPiece(string piece)
            {
                if (string.IsNullOrEmpty(piece)) return;
                if (firstTokenMs < 0)
                {
                    firstTokenMs = stopwatch.ElapsedMilliseconds;
                    AppLog.Info($"AI 分段首字: {chunkLabel}, TTFT={firstTokenMs}ms");
                }
                content.Append(piece);
                onDelta(piece);
            }

            void HandleSseData(string data)
            {
                if (data.Length == 0) return;
                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(data);
                }
                catch (JsonException)
                {
                    AppLog.Warn($"AI 流式响应中有无法解析的数据行（已跳过）: {Truncate(data, 200)}");
                    return;
                }

                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) return;

                    if (root.TryGetProperty("error", out var err))
                    {
                        var message = err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var m)
                            ? m.GetString()
                            : err.ToString();
                        throw new InvalidOperationException($"AI 服务返回错误：{message}");
                    }

                    if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                    {
                        if (usage.TryGetProperty("completion_tokens", out var ctEl) && ctEl.TryGetInt64(out var ctVal))
                            completionTokens = ctVal;
                        if (usage.TryGetProperty("prompt_tokens", out var ptEl) && ptEl.TryGetInt64(out var ptVal))
                            promptTokens = ptVal;
                    }

                    if (!root.TryGetProperty("choices", out var choices) ||
                        choices.ValueKind != JsonValueKind.Array ||
                        choices.GetArrayLength() == 0)
                        return;

                    var choice = choices[0];
                    if (choice.ValueKind != JsonValueKind.Object) return;

                    if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                    {
                        if (delta.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String)
                            AppendPiece(contentEl.GetString() ?? "");
                        if (delta.TryGetProperty("reasoning_content", out var reasoningEl) && reasoningEl.ValueKind == JsonValueKind.String)
                            reasoningChars += (reasoningEl.GetString() ?? "").Length;
                    }

                    // 兜底：部分网关即使 stream=true 也会用 message.content 返回完整内容
                    if (choice.TryGetProperty("message", out var messageEl) && messageEl.ValueKind == JsonValueKind.Object &&
                        messageEl.TryGetProperty("content", out var msgContentEl) && msgContentEl.ValueKind == JsonValueKind.String &&
                        content.Length == 0)
                    {
                        AppendPiece(msgContentEl.GetString() ?? "");
                    }

                    if (choice.TryGetProperty("finish_reason", out var finishEl) && finishEl.ValueKind == JsonValueKind.String)
                        finishReason = finishEl.GetString() ?? "";
                }
            }

            while (true)
            {
                var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                if (line is null) break;

                if (!sawNonEmptyLine)
                {
                    line = line.TrimStart('\uFEFF');
                    if (line.Length == 0) continue;
                    sawNonEmptyLine = true;
                }

                var trimmed = line.Trim();
                if (trimmed.Length == 0) continue;

                if (!sseMode)
                {
                    if (trimmed.StartsWith("data:", StringComparison.Ordinal))
                    {
                        sseMode = true;
                        var data = trimmed["data:".Length..].Trim();
                        if (data.Length > 0 && !data.Equals("[DONE]", StringComparison.Ordinal))
                            HandleSseData(data);
                        if (data.Equals("[DONE]", StringComparison.Ordinal)) break;
                        continue;
                    }

                    if (trimmed.StartsWith(":", StringComparison.Ordinal) ||
                        trimmed.StartsWith("event:", StringComparison.Ordinal) ||
                        trimmed.StartsWith("id:", StringComparison.Ordinal) ||
                        trimmed.StartsWith("retry:", StringComparison.Ordinal))
                        continue;

                    // 非流式 JSON（服务端忽略 stream=true）：整段读取并解析
                    rawFallback.Append(line).Append('\n');
                    rawFallback.Append(await reader.ReadToEndAsync(token).ConfigureAwait(false));
                    var parsed = ParseChatContent(rawFallback.ToString());
                    AppendPiece(parsed);
                    finishReason = "non-stream-fallback";
                    break;
                }

                if (trimmed.StartsWith("data:", StringComparison.Ordinal))
                {
                    var data = trimmed["data:".Length..].Trim();
                    if (data.Length == 0) continue;
                    if (data.Equals("[DONE]", StringComparison.Ordinal)) break;
                    HandleSseData(data);
                }
                // 其他 SSE 字段（event: / id: / retry: / 注释）忽略
            }

            var rawText = content.ToString();
            if (string.IsNullOrWhiteSpace(rawText))
                throw new InvalidOperationException("AI 服务返回了空内容，请检查模型名称是否正确或稍后重试。");

            var cleaned = StripOuterCodeFence(rawText.Trim());
            AppLog.Info(
                $"AI 分段请求完成: {chunkLabel}, chars={userContent.Length}, TTFT={firstTokenMs}ms, " +
                $"elapsed={stopwatch.ElapsedMilliseconds}ms, outputChars={cleaned.Length}, " +
                $"completionTokens={(completionTokens?.ToString() ?? "n/a")}, promptTokens={(promptTokens?.ToString() ?? "n/a")}, " +
                $"reasoningChars={reasoningChars}, finish={finishReason}, sse={sseMode}");
            return cleaned;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            AppLog.Warn($"AI 分段请求超时: {chunkLabel}, elapsed={stopwatch.ElapsedMilliseconds}ms, timeout={StreamTimeoutSeconds}s");
            throw new InvalidOperationException($"翻译请求超时（{StreamTimeoutSeconds} 秒），请检查网络或稍后重试。");
        }
        catch (OperationCanceledException)
        {
            AppLog.Info($"AI 分段请求已取消: {chunkLabel}, elapsed={stopwatch.ElapsedMilliseconds}ms");
            throw;
        }
        catch (HttpRequestException ex)
        {
            AppLog.Warn($"AI 分段请求网络错误: {chunkLabel}, elapsed={stopwatch.ElapsedMilliseconds}ms, error={ex.Message}");
            throw new InvalidOperationException($"无法连接 AI 服务：{ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            AppLog.Warn($"AI 分段请求失败: {chunkLabel}, elapsed={stopwatch.ElapsedMilliseconds}ms, error={ex.Message}");
            throw;
        }
    }

    /// <summary>判断分段翻译错误是否值得重试（超时、网络、限流、5xx、空/无法解析响应等；配置错误不重试）。</summary>
    private static bool IsRetryableTranslationError(Exception ex)
    {
        if (ex is not InvalidOperationException) return false;
        var msg = ex.Message;
        if (msg.Contains("API Key", StringComparison.Ordinal) ||
            msg.Contains("未启用", StringComparison.Ordinal) ||
            msg.Contains("未填写", StringComparison.Ordinal) ||
            msg.Contains("无效", StringComparison.Ordinal) ||
            msg.Contains("不存在", StringComparison.Ordinal) ||
            msg.Contains("没有访问权限", StringComparison.Ordinal) ||
            msg.Contains("请求被拒绝", StringComparison.Ordinal) ||
            msg.Contains("不符合", StringComparison.Ordinal))
            return false;
        return true;
    }

    private static string ParseChatContent(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("AI 服务返回格式不符合 OpenAI Chat Completions 规范（缺少 choices）。");

            if (root.TryGetProperty("error", out var err))
            {
                var message = err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var m)
                    ? m.GetString()
                    : err.ToString();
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

    private static string SafeEndpoint(string? url)
    {
        if (Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri))
            return uri.GetLeftPart(UriPartial.Path);
        return "(invalid)";
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    private static string StripOuterCodeFence(string text)
    {
        if (!text.StartsWith("```", StringComparison.Ordinal)) return text;
        var firstNewline = text.IndexOf('\n');
        if (firstNewline < 0) return text;
        var lastFence = text.LastIndexOf("```", StringComparison.Ordinal);
        if (lastFence <= firstNewline) return text;
        return text[(firstNewline + 1)..lastFence].Trim();
    }

    /// <summary>流式显示时把各分段已有内容按顺序拼接（空分段跳过）。</summary>
    private static string BuildPartialSnapshot(StringBuilder[] buffers)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < buffers.Length; i++)
        {
            if (buffers[i].Length == 0) continue;
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append(buffers[i]);
        }
        return sb.ToString();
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
