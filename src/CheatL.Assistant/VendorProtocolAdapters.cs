using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CheatL.Assistant;

public enum AiWireProtocol
{
    OpenAiCompatible,
    DeepSeek,
    OpenAiEffort,
    OpenRouter,
    Anthropic,
    Gemini,
    AzureOpenAi
}

public sealed record AiConnectionProbeResult(
    bool Ok,
    AiWireProtocol Protocol,
    long LatencyMs,
    int DiscoveredModels,
    bool ModelFoundInCatalog,
    string Summary);

public static class VendorProtocolAdapters
{
    public const string DefaultAnthropicVersion = "2023-06-01";
    public const string DefaultAzureApiVersion = "2024-10-21";
    public const string OpenRouterReferer = "https://github.com/Hann428/TTC";
    public const string OpenRouterTitle = "TTC (Cheat L)";

    // Cherry Studio style per-(origin, model) in-memory cache of endpoints that required 400/422 param degradation.
    // Bounded to 512 entries, never persisted to disk, never stores credentials or full URLs.
    static readonly ConcurrentDictionary<string, byte> DegradedParamCache = new(StringComparer.OrdinalIgnoreCase);

    internal static void ClearDegradedParamCache() => DegradedParamCache.Clear();

    static string? BuildDegradeCacheKey(Uri? uri, byte[] rawBody)
    {
        if (uri == null || !uri.IsAbsoluteUri || rawBody.Length == 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("model", out var m)
                || m.ValueKind != JsonValueKind.String)
                return null;
            string model = m.GetString()?.Trim() ?? "";
            if (model.Length == 0 || model.Length > 160) return null;
            return uri.GetLeftPart(UriPartial.Authority) + "|" + model;
        }
        catch { return null; }
    }

    internal static bool ShouldPreDegrade(Uri? uri, byte[] rawBody)
        => BuildDegradeCacheKey(uri, rawBody) is { } key && DegradedParamCache.ContainsKey(key);

    internal static void RememberDegraded(Uri? uri, byte[] originalBody)
    {
        if (BuildDegradeCacheKey(uri, originalBody) is not { } key) return;
        if (DegradedParamCache.Count >= 512) DegradedParamCache.Clear();
        DegradedParamCache[key] = 1;
    }

    internal static bool IsOpenRouterHost(Uri? uri) =>
        uri != null && uri.IsAbsoluteUri
        && (uri.Host.Equals("openrouter.ai", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".openrouter.ai", StringComparison.OrdinalIgnoreCase));

    internal static void ApplyOpenRouterAppHeaders(HttpRequestMessage request, Uri? targetUri)
    {
        if (!IsOpenRouterHost(targetUri)) return;
        if (!request.Headers.Contains("HTTP-Referer"))
            request.Headers.TryAddWithoutValidation("HTTP-Referer", OpenRouterReferer);
        if (!request.Headers.Contains("X-Title"))
            request.Headers.TryAddWithoutValidation("X-Title", OpenRouterTitle);
    }

    public static AiWireProtocol ResolveProtocol(AiConnection connection)
    {
        string proto = (connection.ParameterProtocol ?? "auto").Trim().ToLowerInvariant();
        if (proto == "deepseek") return AiWireProtocol.DeepSeek;
        if (proto == "openai_effort") return AiWireProtocol.OpenAiEffort;
        if (proto == "openrouter") return AiWireProtocol.OpenRouter;
        if (proto == "anthropic") return AiWireProtocol.Anthropic;
        if (proto == "gemini") return AiWireProtocol.Gemini;
        if (proto == "azure") return AiWireProtocol.AzureOpenAi;
        if (proto == "generic") return AiWireProtocol.OpenAiCompatible;

        if (Uri.TryCreate(UnpinEndpoint(connection.Endpoint), UriKind.Absolute, out var uri))
        {
            string host = uri.Host.ToLowerInvariant();
            string path = uri.AbsolutePath.TrimEnd('/').ToLowerInvariant();
            if (host.EndsWith(".openai.azure.com", StringComparison.Ordinal)
                || host.EndsWith(".cognitiveservices.azure.com", StringComparison.Ordinal))
                return AiWireProtocol.AzureOpenAi;
            if (host == "api.anthropic.com")
                return AiWireProtocol.Anthropic;
            if (host == "generativelanguage.googleapis.com"
                && !path.EndsWith("/openai", StringComparison.Ordinal)
                && !path.Contains("/openai/", StringComparison.Ordinal))
                return AiWireProtocol.Gemini;
            if (host == "api.deepseek.com")
                return AiWireProtocol.DeepSeek;
            if (host == "openrouter.ai" || host.EndsWith(".openrouter.ai", StringComparison.Ordinal))
                return AiWireProtocol.OpenRouter;
        }
        return AiWireProtocol.OpenAiCompatible;
    }

    public static string ProtocolDisplayName(AiWireProtocol protocol) => protocol switch
    {
        AiWireProtocol.DeepSeek => "DeepSeek 兼容",
        AiWireProtocol.OpenAiEffort => "OpenAI 标准推理兼容",
        AiWireProtocol.OpenRouter => "OpenRouter 统一推理 (reasoning)",
        AiWireProtocol.Anthropic => "Anthropic 原生 (/v1/messages)",
        AiWireProtocol.Gemini => "Google Gemini 原生 (generateContent)",
        AiWireProtocol.AzureOpenAi => "Azure OpenAI (api-key)",
        _ => "OpenAI 兼容 (/chat/completions)"
    };

    /// <summary>Cherry Studio style trailing '#' pins the exact URL without appending /chat/completions.</summary>
    public static bool IsExactPinnedEndpoint(string? rawEndpoint)
    {
        if (string.IsNullOrWhiteSpace(rawEndpoint)) return false;
        string trimmed = rawEndpoint.Trim();
        int hash = trimmed.IndexOf('#');
        return hash > 0 && hash == trimmed.Length - 1;
    }

    public static string UnpinEndpoint(string? rawEndpoint)
    {
        string trimmed = (rawEndpoint ?? "").Trim();
        return IsExactPinnedEndpoint(trimmed) ? trimmed[..^1] : trimmed;
    }

    internal static bool IsSiliconFlowHost(string? rawEndpoint) =>
        Uri.TryCreate(UnpinEndpoint(rawEndpoint), UriKind.Absolute, out var u)
        && u.Host.Equals("api.siliconflow.cn", StringComparison.OrdinalIgnoreCase);

    /// <summary>Cherry Studio style live request path preview for the UI.</summary>
    public static string BuildRequestUrlPreview(AiConnection connection)
    {
        string raw = (connection.Endpoint ?? "").Trim();
        if (raw.Length == 0) return "";
        bool pinned = IsExactPinnedEndpoint(raw);
        string unpinned = UnpinEndpoint(raw);
        if (!Uri.TryCreate(unpinned, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            return "";

        var protocol = ResolveProtocol(connection);
        string model = string.IsNullOrWhiteSpace(connection.Model) ? "<model>" : connection.Model.Trim();
        string baseClean = StripQuery(uri);
        if (pinned) return $"POST {unpinned}（已通过 # 固定精确路径）";

        // Cherry Studio style full-endpoint mistake detection before user clicks Send.
        string pathLower = uri.AbsolutePath.TrimEnd('/').ToLowerInvariant();
        if (pathLower.EndsWith("/chat/completions", StringComparison.Ordinal)
            || pathLower.EndsWith("/responses", StringComparison.Ordinal)
            || pathLower.EndsWith("/messages", StringComparison.Ordinal)
            || pathLower.Contains(":generatecontent", StringComparison.Ordinal)
            || pathLower.Contains(":streamgeneratecontent", StringComparison.Ordinal))
        {
            return "⚠ 疑似贴入了完整接口路径（请删掉末尾路径，或在末尾加 # 固定精确地址）";
        }

        return protocol switch
        {
            AiWireProtocol.Anthropic => $"POST {(baseClean.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? baseClean + "/messages" : baseClean + "/v1/messages")}",
            AiWireProtocol.Gemini => $"POST {(baseClean.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase) || baseClean.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? baseClean : baseClean + "/v1beta")}/models/{Uri.EscapeDataString(model.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? model["models/".Length..] : model)}:{(connection.Streaming ? "streamGenerateContent?alt=sse" : "generateContent")}",
            AiWireProtocol.AzureOpenAi => $"POST {(baseClean.Contains("/openai/deployments/", StringComparison.OrdinalIgnoreCase) ? baseClean + "/chat/completions" : baseClean + "/openai/deployments/" + Uri.EscapeDataString(model) + "/chat/completions")}?api-version={Uri.EscapeDataString(ExtractAzureApiVersion(uri))}",
            _ => $"POST {baseClean}/chat/completions"
        };
    }

    /// <summary>One-API/New-API/LiteLLM bare-domain rescue: retries /v1/... on same origin when root /chat/completions or /models returns 404.</summary>
    internal static bool TryBuildV1FallbackUri(Uri? requestUri, out Uri v1Uri)
    {
        v1Uri = null!;
        if (requestUri == null || !requestUri.IsAbsoluteUri) return false;
        string path = requestUri.AbsolutePath;
        if (path.Equals("/chat/completions", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/models", StringComparison.OrdinalIgnoreCase))
        {
            var b = new UriBuilder(requestUri) { Path = "/v1" + path };
            v1Uri = b.Uri;
            return true;
        }
        return false;
    }

    /// <summary>Strips inline &lt;think&gt;...&lt;/think&gt; blocks injected by One-API/New-API/open-weight reasoning gateways before JSON unwrapping.</summary>
    internal static string StripLeadingThinkForJson(string text)
    {
        string trimmed = text.TrimStart();
        if (!trimmed.StartsWith("<think>", StringComparison.OrdinalIgnoreCase)) return text;
        int end = trimmed.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        return end >= 0 ? trimmed[(end + 8)..].TrimStart() : text;
    }

    internal static bool IsAllowedAzureEndpoint(AiConnection connection, Uri uri)
    {
        string host = uri.Host.ToLowerInvariant();
        bool azureHost = host.EndsWith(".openai.azure.com", StringComparison.Ordinal)
            || host.EndsWith(".cognitiveservices.azure.com", StringComparison.Ordinal);
        bool explicitAzure = string.Equals(connection.ParameterProtocol, "azure", StringComparison.OrdinalIgnoreCase);
        if (!azureHost && !explicitAzure) return false;
        if (string.IsNullOrEmpty(uri.Query)) return true;

        // Only allow a single safe ?api-version=... parameter; never allow keys or arbitrary params in URL.
        string query = uri.Query.TrimStart('?');
        string[] parts = query.Split('&', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 1) return false;
        int eq = parts[0].IndexOf('=');
        if (eq <= 0) return false;
        string k = parts[0][..eq];
        string v = parts[0][(eq + 1)..];
        return k.Equals("api-version", StringComparison.OrdinalIgnoreCase)
            && v.Length is >= 4 and <= 40
            && v.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '.' or '_');
    }

    internal static string ExtractAzureApiVersion(Uri uri)
    {
        if (!string.IsNullOrEmpty(uri.Query))
        {
            string q = uri.Query.TrimStart('?');
            int eq = q.IndexOf('=');
            if (eq > 0 && q[..eq].Equals("api-version", StringComparison.OrdinalIgnoreCase))
                return q[(eq + 1)..];
        }
        return DefaultAzureApiVersion;
    }

    internal static string StripQuery(Uri uri)
    {
        var b = new UriBuilder(uri) { Query = "", Fragment = "" };
        return b.Uri.AbsoluteUri.TrimEnd('/');
    }

    /// <summary>Extracts ONLY static safe vendor error codes (never echoes raw vendor body or keys).</summary>
    public static string ClassifySafeHttpFailure(int statusCode, string? rawBody)
    {
        string lower = (rawBody ?? "").ToLowerInvariant();
        if (lower.Contains("unsupported_country_region_territory", StringComparison.Ordinal)
            || lower.Contains("region_not_supported", StringComparison.Ordinal)
            || lower.Contains("country_not_supported", StringComparison.Ordinal))
            return $"当前网络地区受服务商限制（HTTP {statusCode}）；请切换网络出口，或改用国内直连平台 / 底部免 Key 网页伴侣。";
        if (lower.Contains("insufficient_quota", StringComparison.Ordinal)
            || lower.Contains("insufficient_balance", StringComparison.Ordinal)
            || lower.Contains("credit balance is too low", StringComparison.Ordinal)
            || lower.Contains("quota exceeded", StringComparison.Ordinal))
            return $"账户余额或免费额度不足（HTTP {statusCode}）；请到服务商控制台充值，或切换免费平台（如魔搭 / 硅基流动 / OpenRouter 免费模型）。";
        if (lower.Contains("model_not_found", StringComparison.Ordinal)
            || lower.Contains("does not exist", StringComparison.Ordinal)
            || lower.Contains("not_found_error", StringComparison.Ordinal)
            || lower.Contains("model_decommissioned", StringComparison.Ordinal))
            return $"所填模型标识不存在或已下线（HTTP {statusCode}）；请点「获取模型」刷新列表，或重套最新平台预设。";
        if (lower.Contains("invalid_api_key", StringComparison.Ordinal)
            || lower.Contains("authentication_error", StringComparison.Ordinal)
            || lower.Contains("incorrect api key", StringComparison.Ordinal))
            return $"API Key 无效或格式不匹配（HTTP {statusCode}）；请重新粘贴对应平台的密钥。";
        if (lower.Contains("context_length_exceeded", StringComparison.Ordinal)
            || lower.Contains("maximum context length", StringComparison.Ordinal)
            || lower.Contains("prompt is too long", StringComparison.Ordinal))
            return $"输入超出该模型上下文窗口（HTTP {statusCode}）；请精简参考内容或换大上下文模型。";

        if (lower.Contains("overloaded_error", StringComparison.Ordinal))
            return $"服务端当前过载（HTTP {statusCode}）；已等待重试仍繁忙，请稍后再试或临时切换备用平台。";

        return statusCode switch
        {
            401 => "认证失败（401），请检查密钥与服务地址。",
            403 => "服务拒绝访问（403），请检查账户权限或地区限制。",
            404 => "服务地址或模型不存在（404），请核对基础地址及模型标识。",
            429 => "请求受限或额度不足（429），请稍后再试或核对服务额度。",
            529 => "服务端当前过载（529），请稍后再试。",
            >= 300 and < 400 => "服务要求重定向，已停止；请直接填写最终服务地址。",
            >= 500 => "服务端暂时异常，请稍后再试。",
            _ => $"服务返回错误（HTTP {statusCode}），请检查协议、模型和参数；服务原始错误未写入日志。"
        };
    }

    /// <summary>LiteLLM-inspired parameter degradation: strips optional reasoning fields and falls back max_completion_tokens -> max_tokens.</summary>
    internal static bool TryBuildDegradedOpenAiBody(byte[] rawBody, out byte[] degraded)
    {
        degraded = [];
        if (rawBody.Length == 0) return false;
        try
        {
            var node = JsonNode.Parse(rawBody) as JsonObject;
            if (node == null) return false;
            bool changed = false;
            if (node.Remove("reasoning_effort")) changed = true;
            if (node.Remove("reasoning")) changed = true;
            if (node.Remove("thinking")) changed = true;
            if (node.Remove("enable_thinking")) changed = true;
            if (node.Remove("thinking_budget")) changed = true;
            if (node.Remove("output_config")) changed = true;
            if (node.Remove("stream_options")) changed = true;
            if (node.TryGetPropertyValue("max_completion_tokens", out var mct) && mct != null && !node.ContainsKey("max_tokens"))
            {
                node.Remove("max_completion_tokens");
                node["max_tokens"] = mct.DeepClone();
                changed = true;
            }
            if (!changed) return false;
            degraded = Encoding.UTF8.GetBytes(node.ToJsonString());
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryBuildDegradedAnthropicBody(byte[] rawBody, out byte[] degraded)
    {
        degraded = [];
        if (rawBody.Length == 0) return false;
        try
        {
            var node = JsonNode.Parse(rawBody) as JsonObject;
            if (node == null || !node.Remove("thinking")) return false;
            degraded = Encoding.UTF8.GetBytes(node.ToJsonString());
            return true;
        }
        catch { return false; }
    }

    internal static bool TryBuildDegradedGeminiBody(byte[] rawBody, out byte[] degraded)
    {
        degraded = [];
        if (rawBody.Length == 0) return false;
        try
        {
            var node = JsonNode.Parse(rawBody) as JsonObject;
            if (node?["generationConfig"] is not JsonObject gen || !gen.Remove("thinkingConfig")) return false;
            degraded = Encoding.UTF8.GetBytes(node.ToJsonString());
            return true;
        }
        catch { return false; }
    }

    static TimeSpan? NativeRetryDelay(HttpResponseMessage response, int attempt)
    {
        if (attempt is < 0 or >= 2 || (int)response.StatusCode is not (429 or 500 or 502 or 503 or 504 or 529))
            return null;
        var hint = response.Headers.RetryAfter;
        if (hint == null && response.Headers.Contains("Retry-After")) return null;
        var wait = hint?.Delta ?? (hint?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.Zero;
        if (wait > TimeSpan.FromSeconds(5)) return null;
        var floor = TimeSpan.FromMilliseconds(200 << attempt);
        return wait < floor ? floor : wait;
    }

    delegate bool BodyDegrader(byte[] original, out byte[] degraded);

    static async Task<HttpResponseMessage> SendNativeHttpWithResilienceAsync(
        HttpClient http,
        Uri endpoint,
        string url,
        byte[] initialBody,
        Action<HttpRequestMessage> applyHeaders,
        BodyDegrader degrader,
        CancellationToken token)
    {
        bool retryTransient = !AiConnection.IsLoopbackOrPrivateLan(endpoint);
        byte[] body = initialBody;
        bool degraded = false;
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new ByteArrayContent(body)
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            applyHeaders(req);
            var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!degraded && (int)resp.StatusCode is 400 or 422 && degrader(body, out byte[] nextBody))
            {
                resp.Dispose();
                body = nextBody;
                degraded = true;
                attempt--;
                continue;
            }
            if (retryTransient && NativeRetryDelay(resp, attempt) is { } wait)
            {
                resp.Dispose();
                await Task.Delay(wait, token).ConfigureAwait(false);
                continue;
            }
            return resp;
        }
    }

    internal static async Task<AiAnswer> SendNativeAsync(
        AiWireProtocol protocol,
        AiConnection connection,
        AiDraft draft,
        Uri endpoint,
        int maxOutputTokens,
        Action<string>? progress,
        CancellationToken token,
        HttpMessageHandler? handler)
    {
        return protocol switch
        {
            AiWireProtocol.Anthropic => await SendAnthropicAsync(connection, draft, endpoint, maxOutputTokens, progress, token, handler).ConfigureAwait(false),
            AiWireProtocol.Gemini => await SendGeminiAsync(connection, draft, endpoint, maxOutputTokens, progress, token, handler).ConfigureAwait(false),
            AiWireProtocol.AzureOpenAi => await SendAzureOpenAiAsync(connection, draft, endpoint, maxOutputTokens, progress, token, handler).ConfigureAwait(false),
            _ => throw new InvalidOperationException("Unsupported native wire protocol.")
        };
    }

    static HttpClient CreateBoundedClient(Uri endpoint, long maxBytes, HttpMessageHandler? handler)
    {
        HttpMessageHandler inner = handler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = !AiConnection.IsLoopbackOrPrivateLan(endpoint)
        };
        return new HttpClient(new ResponseLimitHandler(inner, maxBytes: maxBytes)) { Timeout = Timeout.InfiniteTimeSpan };
    }

    static async Task<AiAnswer> SendAnthropicAsync(
        AiConnection connection,
        AiDraft draft,
        Uri endpoint,
        int maxOutputTokens,
        Action<string>? progress,
        CancellationToken token,
        HttpMessageHandler? handler)
    {
        string baseClean = StripQuery(endpoint);
        string url = baseClean.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? baseClean + "/messages"
            : baseClean + "/v1/messages";

        var payload = new Dictionary<string, object>
        {
            ["model"] = connection.Model,
            ["max_tokens"] = maxOutputTokens,
            ["system"] = draft.System,
            ["messages"] = new[] { new { role = "user", content = draft.User } },
            ["stream"] = connection.Streaming
        };
        if (connection.Thinking == "enabled")
        {
            int budget = connection.Effort switch { "low" => 1024, "max" => 6144, _ => 3072 };
            if (maxOutputTokens <= budget) payload["max_tokens"] = budget + 2048;
            payload["thinking"] = new { type = "enabled", budget_tokens = budget };
        }

        using var http = CreateBoundedClient(endpoint, ResponseLimitHandler.DefaultMaxBytes, handler);
        byte[] bodyBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        using var resp = await SendNativeHttpWithResilienceAsync(
            http, endpoint, url, bodyBytes,
            req =>
            {
                if (connection.Key.Length > 0) req.Headers.TryAddWithoutValidation("x-api-key", connection.Key);
                req.Headers.TryAddWithoutValidation("anthropic-version", DefaultAnthropicVersion);
            },
            TryBuildDegradedAnthropicBody,
            token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string errBody = await SafeReadShortErrorAsync(resp, token).ConfigureAwait(false);
            throw new AiFailure("AI-HTTP-" + (int)resp.StatusCode, ClassifySafeHttpFailure((int)resp.StatusCode, errBody));
        }

        if (connection.Streaming)
            return await ReadAnthropicSseAsync(resp, connection, draft, progress, token).ConfigureAwait(false);

        string raw = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        string reportedModel = root.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String
            ? ModelSelection.CleanReported(m.GetString(), connection.Key)
            : "";
        var sb = new StringBuilder();
        if (root.TryGetProperty("content", out var contentArr) && contentArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in contentArr.EnumerateArray())
            {
                if (block.ValueKind == JsonValueKind.Object
                    && block.TryGetProperty("type", out var t) && t.GetString() == "text"
                    && block.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                    sb.Append(txt.GetString());
            }
        }
        bool limited = root.TryGetProperty("stop_reason", out var sr) && sr.ValueKind == JsonValueKind.String && sr.GetString() == "max_tokens";
        return FinalizeNativeAnswer(sb.ToString(), limited, reportedModel, connection, draft);
    }

    static async Task<AiAnswer> ReadAnthropicSseAsync(
        HttpResponseMessage resp,
        AiConnection connection,
        AiDraft draft,
        Action<string>? progress,
        CancellationToken token)
    {
        using var stream = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = new StringBuilder();
        string reportedModel = "";
        bool limited = false;
        bool finished = false;

        while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string data = line[5..].Trim();
            if (data.Length == 0 || data == "[DONE]") { finished = true; break; }
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            string? type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "message_start" && root.TryGetProperty("message", out var msg)
                && msg.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String)
                reportedModel = ModelSelection.CleanReported(m.GetString(), connection.Key);
            else if (type == "content_block_delta" && root.TryGetProperty("delta", out var delta)
                && delta.TryGetProperty("type", out var dt) && dt.GetString() == "text_delta"
                && delta.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
            {
                string chunk = txt.GetString() ?? "";
                if (text.Length + chunk.Length > AssistantClient.OutputLimit)
                {
                    text.Append(chunk.AsSpan(0, AssistantClient.OutputLimit - text.Length));
                    limited = true;
                    break;
                }
                text.Append(chunk);
                progress?.Invoke(AssistantProtocol.Redact(text.ToString(), connection.Key, streaming: true));
            }
            else if (type == "message_delta" && root.TryGetProperty("delta", out var md)
                && md.TryGetProperty("stop_reason", out var sr) && sr.ValueKind == JsonValueKind.String)
            {
                if (sr.GetString() == "max_tokens") limited = true;
                finished = true;
            }
            else if (type == "message_stop")
            {
                finished = true;
            }
        }

        if (!finished && !limited && text.Length == 0)
            throw new AiFailure("AI-STREAM-INCOMPLETE", "Anthropic 流式响应在完成信号前中断。");
        return FinalizeNativeAnswer(text.ToString(), limited, reportedModel, connection, draft);
    }

    static async Task<AiAnswer> SendGeminiAsync(
        AiConnection connection,
        AiDraft draft,
        Uri endpoint,
        int maxOutputTokens,
        Action<string>? progress,
        CancellationToken token,
        HttpMessageHandler? handler)
    {
        string baseClean = StripQuery(endpoint);
        string apiRoot = baseClean.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase)
            || baseClean.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? baseClean
            : baseClean + "/v1beta";
        string modelId = connection.Model.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
            ? connection.Model["models/".Length..]
            : connection.Model;
        string url = connection.Streaming
            ? $"{apiRoot}/models/{Uri.EscapeDataString(modelId)}:streamGenerateContent?alt=sse"
            : $"{apiRoot}/models/{Uri.EscapeDataString(modelId)}:generateContent";

        var genConfig = new Dictionary<string, object> { ["maxOutputTokens"] = maxOutputTokens };
        if (connection.Thinking == "disabled")
        {
            genConfig["thinkingConfig"] = new { thinkingBudget = 0 };
        }
        else if (connection.Thinking == "enabled")
        {
            // LobeChat thinkingResolver: -1 enables Gemini dynamic thinking budget when effort is default.
            int budget = connection.Effort switch { "low" => 1024, "high" => 4096, "max" => 8192, _ => -1 };
            genConfig["thinkingConfig"] = new { thinkingBudget = budget };
        }
        var payload = new Dictionary<string, object>
        {
            ["systemInstruction"] = new { parts = new[] { new { text = draft.System } } },
            ["contents"] = new[] { new { role = "user", parts = new[] { new { text = draft.User } } } },
            ["generationConfig"] = genConfig
        };

        using var http = CreateBoundedClient(endpoint, ResponseLimitHandler.DefaultMaxBytes, handler);
        byte[] bodyBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        using var resp = await SendNativeHttpWithResilienceAsync(
            http, endpoint, url, bodyBytes,
            req =>
            {
                if (connection.Key.Length > 0) req.Headers.TryAddWithoutValidation("x-goog-api-key", connection.Key);
            },
            TryBuildDegradedGeminiBody,
            token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string errBody = await SafeReadShortErrorAsync(resp, token).ConfigureAwait(false);
            throw new AiFailure("AI-HTTP-" + (int)resp.StatusCode, ClassifySafeHttpFailure((int)resp.StatusCode, errBody));
        }

        if (connection.Streaming)
        {
            using var stream = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var sb = new StringBuilder();
            string reportedModel = "";
            bool limited = false;
            while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            {
                token.ThrowIfCancellationRequested();
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                string data = line[5..].Trim();
                if (data.Length == 0 || data == "[DONE]") break;
                ExtractGeminiChunk(data, connection.Key, sb, ref reportedModel, ref limited);
                progress?.Invoke(AssistantProtocol.Redact(sb.ToString(), connection.Key, streaming: true));
                if (limited) break;
            }
            return FinalizeNativeAnswer(sb.ToString(), limited, reportedModel, connection, draft);
        }

        string raw = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        var fullSb = new StringBuilder();
        string fullModel = "";
        bool fullLimited = false;
        ExtractGeminiChunk(raw, connection.Key, fullSb, ref fullModel, ref fullLimited);
        return FinalizeNativeAnswer(fullSb.ToString(), fullLimited, fullModel, connection, draft);
    }

    static void ExtractGeminiChunk(string jsonText, string key, StringBuilder sb, ref string reportedModel, ref bool limited)
    {
        using var doc = JsonDocument.Parse(jsonText);
        var root = doc.RootElement;
        if (root.TryGetProperty("modelVersion", out var mv) && mv.ValueKind == JsonValueKind.String)
            reportedModel = ModelSelection.CleanReported(mv.GetString(), key);
        if (!root.TryGetProperty("candidates", out var cands) || cands.ValueKind != JsonValueKind.Array) return;
        foreach (var cand in cands.EnumerateArray())
        {
            if (cand.TryGetProperty("finishReason", out var fr) && fr.ValueKind == JsonValueKind.String
                && fr.GetString() is "MAX_TOKENS" or "SAFETY" or "RECITATION")
                limited = true;
            if (!cand.TryGetProperty("content", out var content)
                || !content.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var part in parts.EnumerateArray())
            {
                // Skip thought parts (thought: true) so reasoning doesn't pollute clean final answer or JSON.
                if (part.TryGetProperty("thought", out var th) && th.ValueKind == JsonValueKind.True) continue;
                if (part.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                {
                    string chunk = txt.GetString() ?? "";
                    if (sb.Length + chunk.Length > AssistantClient.OutputLimit)
                    {
                        sb.Append(chunk.AsSpan(0, AssistantClient.OutputLimit - sb.Length));
                        limited = true;
                        return;
                    }
                    sb.Append(chunk);
                }
            }
        }
    }

    static async Task<AiAnswer> SendAzureOpenAiAsync(
        AiConnection connection,
        AiDraft draft,
        Uri endpoint,
        int maxOutputTokens,
        Action<string>? progress,
        CancellationToken token,
        HttpMessageHandler? handler)
    {
        string apiVersion = ExtractAzureApiVersion(endpoint);
        string baseClean = StripQuery(endpoint);
        string url = baseClean.Contains("/openai/deployments/", StringComparison.OrdinalIgnoreCase)
            ? $"{baseClean}/chat/completions?api-version={Uri.EscapeDataString(apiVersion)}"
            : $"{baseClean}/openai/deployments/{Uri.EscapeDataString(connection.Model)}/chat/completions?api-version={Uri.EscapeDataString(apiVersion)}";

        var payload = new Dictionary<string, object>
        {
            ["messages"] = new[]
            {
                new { role = "system", content = draft.System },
                new { role = "user", content = draft.User }
            },
            ["max_completion_tokens"] = maxOutputTokens,
            ["stream"] = connection.Streaming
        };
        if (connection.Thinking == "enabled" && connection.Effort != "default")
            payload["reasoning_effort"] = connection.Effort;

        using var http = CreateBoundedClient(endpoint, ResponseLimitHandler.DefaultMaxBytes, handler);
        byte[] bodyBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        using var resp = await SendNativeHttpWithResilienceAsync(
            http, endpoint, url, bodyBytes,
            req =>
            {
                if (connection.Key.Length > 0) req.Headers.TryAddWithoutValidation("api-key", connection.Key);
            },
            TryBuildDegradedOpenAiBody,
            token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string errBody = await SafeReadShortErrorAsync(resp, token).ConfigureAwait(false);
            throw new AiFailure("AI-HTTP-" + (int)resp.StatusCode, ClassifySafeHttpFailure((int)resp.StatusCode, errBody));
        }
        if (connection.Streaming)
        {
            using var stream = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var sb = new StringBuilder();
            string reportedModel = "";
            bool limited = false;
            while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            {
                token.ThrowIfCancellationRequested();
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                string data = line[5..].Trim();
                if (data.Length == 0 || data == "[DONE]") break;
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;
                if (root.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String)
                    reportedModel = ModelSelection.CleanReported(m.GetString(), connection.Key);
                if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
                {
                    var c0 = choices[0];
                    if (c0.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String && fr.GetString() == "length")
                        limited = true;
                    if (c0.TryGetProperty("delta", out var d) && d.TryGetProperty("content", out var ct) && ct.ValueKind == JsonValueKind.String)
                    {
                        string chunk = ct.GetString() ?? "";
                        if (sb.Length + chunk.Length > AssistantClient.OutputLimit)
                        {
                            sb.Append(chunk.AsSpan(0, AssistantClient.OutputLimit - sb.Length));
                            limited = true;
                            break;
                        }
                        sb.Append(chunk);
                        progress?.Invoke(AssistantProtocol.Redact(sb.ToString(), connection.Key, streaming: true));
                    }
                }
            }
            return FinalizeNativeAnswer(sb.ToString(), limited, reportedModel, connection, draft);
        }
        else
        {
            string raw = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            string reportedModel = root.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String
                ? ModelSelection.CleanReported(m.GetString(), connection.Key)
                : "";
            string content = "";
            bool limited = false;
            if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
            {
                var c0 = choices[0];
                if (c0.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String && fr.GetString() == "length")
                    limited = true;
                if (c0.TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var ct) && ct.ValueKind == JsonValueKind.String)
                    content = ct.GetString() ?? "";
            }
            return FinalizeNativeAnswer(content, limited, reportedModel, connection, draft);
        }
    }

    static AiAnswer FinalizeNativeAnswer(string rawText, bool limited, string reportedModel, AiConnection connection, AiDraft draft)
    {
        string result = rawText;
        if (result.Length > AssistantClient.OutputLimit)
        {
            result = result[..AssistantClient.OutputLimit];
            limited = true;
        }
        if (string.IsNullOrWhiteSpace(result))
            throw limited
                ? new AiFailure("AI-OUTPUT-LIMIT", "服务已耗尽本次输出令牌预算，尚无最终答案；可调低/关闭思考或缩短问题后手动重试。")
                : new AiFailure("AI-EMPTY", "服务未返回文本；请检查模型/协议，或关闭流式后重试。");
        if (limited && result.Length > 0 && char.IsHighSurrogate(result[^1])) result = result[..^1];
        if (draft.TtcTableGeneration && !limited)
            result = AssistantProtocol.UnwrapJson(StripLeadingThinkForJson(result));
        return new AiAnswer(AssistantProtocol.Redact(result, connection.Key, streaming: limited), limited, reportedModel);
    }

    internal static async Task<AiModelCatalog> ListNativeModelsAsync(
        AiWireProtocol protocol,
        AiConnection connection,
        Uri endpoint,
        CancellationToken token,
        HttpMessageHandler? handler)
    {
        using var http = CreateBoundedClient(endpoint, ModelSelection.CatalogByteLimit, handler);
        string baseClean = StripQuery(endpoint);
        string url;
        using var req = new HttpRequestMessage(HttpMethod.Get, "");
        if (protocol == AiWireProtocol.Anthropic)
        {
            url = baseClean.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? baseClean + "/models" : baseClean + "/v1/models";
            if (connection.Key.Length > 0) req.Headers.TryAddWithoutValidation("x-api-key", connection.Key);
            req.Headers.TryAddWithoutValidation("anthropic-version", DefaultAnthropicVersion);
        }
        else if (protocol == AiWireProtocol.Gemini)
        {
            string apiRoot = baseClean.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase) || baseClean.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                ? baseClean : baseClean + "/v1beta";
            url = apiRoot + "/models?pageSize=1000";
            if (connection.Key.Length > 0) req.Headers.TryAddWithoutValidation("x-goog-api-key", connection.Key);
        }
        else
        {
            string apiVer = ExtractAzureApiVersion(endpoint);
            int depIdx = baseClean.IndexOf("/openai/deployments/", StringComparison.OrdinalIgnoreCase);
            string rootUrl = depIdx > 0 ? baseClean[..depIdx] : baseClean;
            url = $"{rootUrl}/openai/models?api-version={Uri.EscapeDataString(apiVer)}";
            if (connection.Key.Length > 0) req.Headers.TryAddWithoutValidation("api-key", connection.Key);
        }
        req.RequestUri = new Uri(url, UriKind.Absolute);

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string errBody = await SafeReadShortErrorAsync(resp, token).ConfigureAwait(false);
            throw new AiFailure("AI-MODELS-HTTP-" + (int)resp.StatusCode, ClassifySafeHttpFailure((int)resp.StatusCode, errBody));
        }
        using var stream = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 16 }, token).ConfigureAwait(false);
        if (json.RootElement.ValueKind != JsonValueKind.Object)
            throw new AiFailure("AI-MODELS-PROTOCOL", "服务未返回可识别的模型列表，可继续手填模型。");

        string listProp = protocol == AiWireProtocol.Gemini ? "models" : "data";
        if (!json.RootElement.TryGetProperty(listProp, out var arr) || arr.ValueKind != JsonValueKind.Array)
            throw new AiFailure("AI-MODELS-PROTOCOL", "服务未返回可识别的模型列表，可继续手填模型。");

        var models = new List<AiModel>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int totalDeclared = 0;
        bool truncated = false;
        foreach (var item in arr.EnumerateArray())
        {
            totalDeclared++;
            if (models.Count >= ModelSelection.MaxCatalogModels) { truncated = true; continue; }
            if (item.ValueKind != JsonValueKind.Object) continue;
            string? rawId = protocol == AiWireProtocol.Gemini
                ? (item.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() : null)
                : (item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null);
            if (string.IsNullOrWhiteSpace(rawId)) continue;
            if (protocol == AiWireProtocol.Gemini && rawId.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
                rawId = rawId["models/".Length..];
            string cleanId = ModelSelection.CleanReported(rawId, connection.Key);
            if (cleanId.Length is 0 or > 160 || !seen.Add(cleanId)) continue;
            string? rawName = item.TryGetProperty("displayName", out var dn) && dn.ValueKind == JsonValueKind.String ? dn.GetString()
                : item.TryGetProperty("display_name", out var dn2) && dn2.ValueKind == JsonValueKind.String ? dn2.GetString()
                : item.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String ? nm.GetString()
                : null;
            models.Add(new AiModel(cleanId, ModelSelection.CleanReported(rawName, connection.Key), [], ""));
        }
        return new AiModelCatalog(models, totalDeclared, truncated);
    }

    /// <summary>Two-stage connectivity probe: Stage 1 zero-token /models, Stage 2 Cherry Studio style 15s minimal 'hi' probe when /models is disabled.</summary>
    public static async Task<AiConnectionProbeResult> TestConnectionAsync(
        AiConnection connection,
        CancellationToken token,
        HttpMessageHandler? handler = null)
    {
        var protocol = ResolveProtocol(connection);
        var sw = Stopwatch.StartNew();
        try
        {
            _ = connection.Validate(requireCredential: true, requireModel: false);
            var catalog = await ModelSelection.ListCatalogAsync(connection, token, handler).ConfigureAwait(false);
            sw.Stop();
            bool hasModel = !string.IsNullOrWhiteSpace(connection.Model)
                && catalog.Models.Any(m => m.Id.Equals(connection.Model, StringComparison.OrdinalIgnoreCase));
            string modelNote = string.IsNullOrWhiteSpace(connection.Model)
                ? ""
                : hasModel ? $"；模型「{connection.Model}」在目录中已确认" : $"；未在目录中见到「{connection.Model}」（部分聚合/自定义模型仍可直调）";
            string v1Note = catalog.AutoV1Fallback ? "；检测到网关需要 /v1 前缀（已自动补全连通，建议在服务地址末尾加上 /v1）" : "";
            return new AiConnectionProbeResult(
                Ok: true,
                Protocol: protocol,
                LatencyMs: sw.ElapsedMilliseconds,
                DiscoveredModels: catalog.Models.Count,
                ModelFoundInCatalog: hasModel,
                Summary: $"连接正常（{ProtocolDisplayName(protocol)} · {sw.ElapsedMilliseconds} ms · 发现 {catalog.Models.Count} 个模型{modelNote}{v1Note}）。");
        }
        catch (AiFailure ex) when (ex.Code is "AI-MODELS-HTTP-404" or "AI-MODELS-HTTP-403" or "AI-MODELS-HTTP-405" or "AI-MODELS-HTTP-501" or "AI-MODELS-PROTOCOL")
        {
            if (string.IsNullOrWhiteSpace(connection.Model))
            {
                sw.Stop();
                return new AiConnectionProbeResult(false, protocol, sw.ElapsedMilliseconds, 0, false,
                    $"目录接口 /models 返回异常（{ex.Code} · {ProtocolDisplayName(protocol)} · {sw.ElapsedMilliseconds} ms；部分中转/私有网关未开放模型列表，不代表对话不可用）；请先填写模型标识再点「测试连接」以执行最小对话探测。");
            }

            // Stage 2 (Cherry Studio checkModel pattern): 15s bounded minimal 'hi' chat probe without reasoning bloat.
            try
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                probeCts.CancelAfter(TimeSpan.FromSeconds(15));
                var minimalConn = new AiConnection(
                    connection.Endpoint,
                    connection.Model,
                    connection.Key,
                    streaming: false,
                    webSearch: false,
                    thinking: "default",
                    effort: "default",
                    parameterProtocol: connection.ParameterProtocol,
                    toolConfirmMode: connection.ToolConfirmMode);
                var answer = await AssistantClient.SendProbeAsync(minimalConn, new AiDraft("test", "hi"), probeCts.Token, handler).ConfigureAwait(false);
                sw.Stop();
                string reported = string.IsNullOrWhiteSpace(answer.ReportedModel) ? connection.Model : answer.ReportedModel;
                return new AiConnectionProbeResult(
                    Ok: true,
                    Protocol: protocol,
                    LatencyMs: sw.ElapsedMilliseconds,
                    DiscoveredModels: 0,
                    ModelFoundInCatalog: true,
                    Summary: $"连接正常（{ProtocolDisplayName(protocol)} · {sw.ElapsedMilliseconds} ms · 网关未开放 /models，已通过最小对话探针实测模型「{reported}」可通）。");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                sw.Stop();
                return new AiConnectionProbeResult(false, protocol, sw.ElapsedMilliseconds, 0, false,
                    $"最小对话探针超时（15 秒 · {ProtocolDisplayName(protocol)}）；请核对网络或中转站延迟。");
            }
            catch (AiFailure chatEx)
            {
                sw.Stop();
                return new AiConnectionProbeResult(false, protocol, sw.ElapsedMilliseconds, 0, false,
                    $"连接测试未通过（{ProtocolDisplayName(protocol)} · {sw.ElapsedMilliseconds} ms · /models 不可用且最小对话探针失败）：{chatEx.Message}");
            }
        }
        catch (AiFailure ex)
        {
            sw.Stop();
            return new AiConnectionProbeResult(false, protocol, sw.ElapsedMilliseconds, 0, false,
                $"连接测试未通过（{ProtocolDisplayName(protocol)} · {sw.ElapsedMilliseconds} ms）：{ex.Message}");
        }
        catch (ArgumentException ex)
        {
            sw.Stop();
            return new AiConnectionProbeResult(false, protocol, sw.ElapsedMilliseconds, 0, false, ex.Message);
        }
    }

    internal static async Task<string> SafeReadShortErrorAsync(HttpResponseMessage resp, CancellationToken token)
    {
        try
        {
            using var s = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            byte[] buf = new byte[2048];
            int n = await s.ReadAsync(buf, token).ConfigureAwait(false);
            return n > 0 ? Encoding.UTF8.GetString(buf, 0, n) : "";
        }
        catch
        {
            return "";
        }
    }
}
