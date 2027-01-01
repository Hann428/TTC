using System.Net.Http.Json;
using System.Text.Json;

namespace CheatL.Assistant;

public sealed record CandidateDisambiguationResult(
    bool UsedLocalModel,
    string SourceTag,
    string SummaryText);

/// <summary>
/// Read-only helper that exposes the trained CandidateDisambiguationReply protocol directly to Page 2.
/// Calls the resident local Ollama model on loopback when ready, or cleanly falls back to deterministic
/// observation-consistency ranking (0 VRAM) when offline. Never writes memory or invents observations.
/// </summary>
public sealed class LocalCandidateDisambiguator : IDisposable
{
    static readonly Uri DefaultEndpoint = new("http://127.0.0.1:11435/");
    static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(1.5);
    static readonly TimeSpan ChatTimeout = TimeSpan.FromSeconds(18);
    const int ResponseLimit = 32 * 1024;

    readonly Uri? pinnedEndpoint;
    readonly HttpClient client;
    readonly CancellationTokenSource shutdown = new();
    readonly CancellationToken stopping;
    int disposed;

    public LocalCandidateDisambiguator(Uri? endpoint = null, HttpMessageHandler? handler = null)
    {
        if (endpoint != null) LocalModelEndpoint.ValidateLoopback(endpoint);
        pinnedEndpoint = endpoint;
        Uri baseAddr = endpoint ?? LocalOllamaRuntime.ActiveEndpoint;

        stopping = shutdown.Token;
        client = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectCallback = AssistantClient.ConnectLoopbackAsync
        })
        {
            BaseAddress = baseAddr,
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    Uri CurrentBaseUri() => pinnedEndpoint ?? LocalOllamaRuntime.ActiveEndpoint;

    public async Task<CandidateDisambiguationResult> DisambiguateAsync(
        string observationGoal,
        IReadOnlyList<CandidateDisambiguationCandidate> candidates,
        IReadOnlyList<string>? staticClues = null,
        CancellationToken ct = default)
    {
        var nonNull = candidates?.Where(c => c != null).Take(5).ToArray() ?? [];
        if (nonNull.Length == 0)
            return new(false, "离线规则", "当前没有可区分的候选。请先扫描或选中 2～5 项候选。");
        if (nonNull.Length == 1)
            return new(false, "离线规则", $"仅剩 1 项候选（{nonNull[0].Id} · {nonNull[0].Label}），可直接核对游戏内效果。");

        var bounded = nonNull;
        string modelName = LocalTrainerTranslator.ActiveModel;

        try
        {
            if (Volatile.Read(ref disposed) == 0 && await IsModelResidentAsync(modelName, ct).ConfigureAwait(false))
            {
                var draft = CandidateDisambiguationReply.Create(observationGoal, bounded, staticClues);
                using var chat = new HttpRequestMessage(HttpMethod.Post, new Uri(CurrentBaseUri(), "/api/chat"))
                {
                    Content = JsonContent.Create(new
                    {
                        model = modelName,
                        stream = false,
                        format = OllamaStructuredSchemas.BuildCandidateDisambiguationSchema(bounded.Select(static c => c.Id)),
                        messages = new[]
                        {
                            new { role = "system", content = draft.System },
                            new { role = "user", content = draft.User }
                        },
                        options = LocalOllamaRuntime.BuildChatOptions(numPredict: CandidateDisambiguationReply.OutputTokens)
                    })
                };
                using var respDoc = await ReadJsonAsync(chat, ChatTimeout, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (modelName == LocalTrainerTranslator.ActiveModel && AssistantProtocol.Complete(respDoc.RootElement, modelName)
                    && respDoc.RootElement.TryGetProperty("message", out var msg)
                    && msg.ValueKind == JsonValueKind.Object
                    && msg.TryGetProperty("content", out var contentEl)
                    && contentEl.ValueKind == JsonValueKind.String
                    && contentEl.GetString() is { Length: > 0 } raw)
                {
                    string clean = LocalAiCacheStore.StripJsonFences(raw);
                    string formatted = draft.Disambiguation!.Read(clean, limited: false);
                    return new(true, modelName, $"[本机 AI 候选区分 · {modelName}]\n{formatted}");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or ArgumentException
            or OperationCanceledException or ObjectDisposedException or InvalidOperationException or AiFailure)
        {
            // Cleanly degrade to deterministic offline ranking below.
        }

        return BuildDeterministicFallback(bounded);
    }

    public static CandidateDisambiguationResult BuildDeterministicFallback(
        IReadOnlyList<CandidateDisambiguationCandidate> candidates)
    {
        var scored = candidates.Where(c => c != null).Select(c =>
        {
            int score = 0;
            foreach (string obs in c.Observations ?? [])
            {
                if (string.IsNullOrEmpty(obs)) continue;
                if (obs.Contains("已核对", StringComparison.Ordinal) || obs.Contains("已确认", StringComparison.Ordinal))
                    score += 4;
                if (obs.Contains("最近变化", StringComparison.Ordinal) && !obs.Contains("尚无变化", StringComparison.Ordinal))
                    score += 3;
                if (obs.Contains("稳定", StringComparison.Ordinal) || obs.Contains("单调", StringComparison.Ordinal))
                    score += 2;
                if (obs.Contains("噪声", StringComparison.Ordinal) || obs.Contains("静态", StringComparison.Ordinal)
                    || obs.Contains("未变化", StringComparison.Ordinal))
                    score -= 3;
            }
            return (Candidate: c, Score: score);
        }).OrderByDescending(x => x.Score).ToArray();
        if (scored.Length == 0)
            return new(false, "离线规则", "当前没有可区分的候选。");

        bool tied = scored.Length >= 2 && scored[0].Score == scored[1].Score;
        var lines = new List<string>();
        if (tied)
            lines.Add("[离线规则排序（未启用本地大模型）] 多项候选当前观察分数相近（A0），建议先在游戏内触发一次明显增减再复核：");
        else
            lines.Add($"[离线规则排序（未启用本地大模型）] 建议优先核对 {scored[0].Candidate.Id}（{scored[0].Candidate.Label}）：");

        for (int i = 0; i < scored.Length; i++)
            lines.Add($"{i + 1}. {scored[i].Candidate.Id} · {scored[i].Candidate.Label}（依据：{(scored[i].Candidate.Observations ?? []).FirstOrDefault() ?? "无"}）");

        return new(false, "离线规则", string.Join("\n", lines));
    }

    async Task<bool> IsModelResidentAsync(string modelName, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(CurrentBaseUri(), "/api/ps"));
        using var doc = await ReadJsonAsync(req, ProbeTimeout, ct).ConfigureAwait(false);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var m in models.EnumerateArray())
        {
            if (m.ValueKind != JsonValueKind.Object) continue;
            string? name = (m.TryGetProperty("model", out var mp) && mp.ValueKind == JsonValueKind.String ? mp.GetString() : null)
                ?? (m.TryGetProperty("name", out var np) && np.ValueKind == JsonValueKind.String ? np.GetString() : null);
            if (!string.Equals(name, modelName, StringComparison.Ordinal))
                continue;
            if (m.TryGetProperty("expires_at", out var expiry))
            {
                if (expiry.ValueKind != JsonValueKind.String || !expiry.TryGetDateTimeOffset(out var expiresAt)
                    || (expiresAt.UtcDateTime.Year > 1 && expiresAt - DateTimeOffset.UtcNow <= TimeSpan.FromSeconds(8)))
                    continue;
            }
            return true;
        }
        return false;
    }

    async Task<JsonDocument> ReadJsonAsync(HttpRequestMessage request, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stopping, ct);
        cts.CancelAfter(timeout);
        using var resp = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode || resp.Content.Headers.ContentLength > ResponseLimit)
            throw new HttpRequestException("Local disambiguation response unavailable.");
        using var body = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[4096];
        while (true)
        {
            int n = await body.ReadAsync(buf, cts.Token).ConfigureAwait(false);
            if (n == 0) break;
            if (ms.Length + n > ResponseLimit)
                throw new JsonException("Response exceeds size limit.");
            ms.Write(buf, 0, n);
        }
        ms.Position = 0;
        return await JsonDocument.ParseAsync(ms, new JsonDocumentOptions { MaxDepth = 16 }, cts.Token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        shutdown.Cancel();
        client.Dispose();
        shutdown.Dispose();
    }
}
