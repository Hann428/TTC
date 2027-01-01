using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace CheatL.Assistant;

public sealed record R04ClueContext(
    string Engine,
    string Entry,
    IReadOnlyList<string> Clues,
    string Evidence,
    string FieldHint = "未知",
    string OpcodeCue = "");

public sealed record R04AdvisorResult(
    R04EnumDecision Decision,
    bool UsedLocalModel,
    string SourceBadge);

/// <summary>
/// Live R04 closed-set enum advisor backed by the v8.0 <c>r04_enum_v8</c> Ollama schema
/// (100% / Macro-F1 1.0000 on 3B v8.0, 96.7% on 7B v8.0) with instant zero-VRAM deterministic fallback.
/// Never claims <c>runtime_verified=true</c> from static clues alone.
/// </summary>
public sealed class LocalR04Advisor
{
    const string SystemPrompt =
        "你是离线单机游戏的字段行为枚举研判助手。根据给定静态线索选择唯一闭集枚举值。" +
        "只返回一个 JSON 对象，包含 basis_code、route_code 和 runtime_verified（无原版实机验证时必须为 false）。" +
        "不要输出自由长句、Markdown 或额外字段。";

    static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(1.5);
    static readonly TimeSpan ChatTimeout = TimeSpan.FromSeconds(16);

    readonly Uri? pinnedEndpoint;
    readonly HttpMessageHandler? customHandler;

    public LocalR04Advisor(Uri? endpoint = null, HttpMessageHandler? handler = null)
    {
        if (endpoint != null) LocalModelEndpoint.ValidateLoopback(endpoint);
        pinnedEndpoint = endpoint;
        customHandler = handler;
    }

    Uri CurrentEndpoint() => pinnedEndpoint ?? LocalOllamaRuntime.ActiveEndpoint;

    public static R04AdvisorResult BuildDeterministicAdvice(R04ClueContext ctx)
    {
        string text = $"{string.Join(" ", ctx.Clues ?? [])} {ctx.Evidence} {ctx.OpcodeCue}".ToLowerInvariant();
        string routeCode;
        if (ContainsAny(text, "阵营", "faction", "team", "enemy", "ally", "友方", "敌我"))
            routeCode = "verify_faction_scope";
        else if (ContainsAny(text, "停用片段有减法", "skip_decrement", "sub ", "subss", "subsd", "dec "))
            routeCode = "distinguish_suppress_vs_refill";
        else if (ContainsAny(text, "乘法", "mul", "imul", "fmul", "倍率"))
            routeCode = "distinguish_rate_vs_balance";
        else if (ContainsAny(text, "宽寄存器", "指针宽度", "pointer_width", "rax", "rbx", "rcx", "rdx", "rsi", "rdi")
                 && ContainsAny(text, "指针", "pointer", "宽寄存器"))
            routeCode = "verify_object_reference";
        else if (ContainsAny(text, "比较", "分支", "cmp ", "test ", "jne", "je ", "jg", "jl", "conditional"))
            routeCode = "verify_branch_ownership";
        else if (ContainsAny(text, "返回", "ret", "early_return"))
            routeCode = "verify_return_and_caller";
        else if (ContainsAny(text, "空操作", "nop"))
            routeCode = "verify_skipped_behavior";
        else if (ContainsAny(text, "上下限", "钳位", "clamp", "bound", "min", "max"))
            routeCode = "verify_value_bounds";
        else if (ContainsAny(text, "资源键", "literal_key", "key_dispatch"))
            routeCode = "locate_by_resource_key";
        else if (ContainsAny(text, "写入", "mov ", "movss", "movsd", "store"))
            routeCode = "trace_written_object";
        else
            routeCode = "keep_unknown";

        R04DecisionContract.TryGetProjection(routeCode, out var proj);
        return new(
            new R04EnumDecision("static_symbol_def", routeCode, RuntimeVerified: false, proj),
            UsedLocalModel: false,
            SourceBadge: "[R04 静态规则]");
    }

    public async Task<R04AdvisorResult> AdviseAsync(R04ClueContext ctx, CancellationToken ct = default)
    {
        var fallback = BuildDeterministicAdvice(ctx);
        Uri origin = CurrentEndpoint();
        string modelTag = LocalTrainerTranslator.ActiveModel;
        if (string.IsNullOrWhiteSpace(modelTag))
            return fallback;

        try
        {
            using var client = CreateClient(origin);
            using (var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                probeCts.CancelAfter(ProbeTimeout);
                using var psReq = new HttpRequestMessage(HttpMethod.Get, "/api/ps");
                using var psResp = await client.SendAsync(psReq, HttpCompletionOption.ResponseHeadersRead, probeCts.Token).ConfigureAwait(false);
                if (!psResp.IsSuccessStatusCode) return fallback;
                string psText = await psResp.Content.ReadAsStringAsync(probeCts.Token).ConfigureAwait(false);
                if (!LocalTroubleshootAdvisor.IsModelResidentInPsJson(psText, modelTag))
                    return fallback;
            }

            var userObj = new
            {
                clues = ctx.Clues ?? [],
                engine = string.IsNullOrWhiteSpace(ctx.Engine) ? "unknown" : ctx.Engine,
                entry = string.IsNullOrWhiteSpace(ctx.Entry) ? "模块扫描" : ctx.Entry,
                evidence = ctx.Evidence ?? "",
                field_hint = string.IsNullOrWhiteSpace(ctx.FieldHint) ? "未知" : ctx.FieldHint,
                op_cue = ctx.OpcodeCue ?? ""
            };

            var payload = new
            {
                model = modelTag,
                stream = false,
                format = OllamaStructuredSchemas.BuildR04EnumDecisionSchema(forceRuntimeVerifiedFalse: true),
                options = LocalOllamaRuntime.BuildChatOptions(numPredict: 96),
                messages = new object[]
                {
                    new { role = "system", content = SystemPrompt },
                    new { role = "user", content = JsonSerializer.Serialize(userObj) }
                }
            };

            using var chatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            chatCts.CancelAfter(ChatTimeout);
            using var chatReq = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            using var resp = await client.SendAsync(chatReq, HttpCompletionOption.ResponseHeadersRead, chatCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return fallback;
            string body = await resp.Content.ReadAsStringAsync(chatCts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
            if (AssistantProtocol.Complete(doc.RootElement, modelTag)
                && doc.RootElement.TryGetProperty("message", out var msg)
                && msg.ValueKind == JsonValueKind.Object
                && msg.TryGetProperty("content", out var contentEl)
                && contentEl.ValueKind == JsonValueKind.String
                && contentEl.GetString() is { Length: > 0 } raw)
            {
                string clean = LocalAiCacheStore.StripJsonFences(raw);
                if (R04DecisionContract.TryParse(clean, allowRuntimeVerified: false, out var decision) && decision != null)
                {
                    string shortName = modelTag.Contains("7b", StringComparison.OrdinalIgnoreCase) ? "7B" : "3B";
                    return new(decision, UsedLocalModel: true, SourceBadge: $"[本机 {shortName} R04 枚举]");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException or OperationCanceledException)
        {
        }

        return fallback;
    }

    static bool ContainsAny(string text, params string[] terms) =>
        terms.Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));

    HttpClient CreateClient(Uri origin)
    {
        if (customHandler != null)
            return new HttpClient(customHandler, disposeHandler: false) { BaseAddress = origin, Timeout = Timeout.InfiniteTimeSpan };
        return new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectCallback = AssistantClient.ConnectLoopbackAsync
        })
        { BaseAddress = origin, Timeout = Timeout.InfiniteTimeSpan };
    }
}
