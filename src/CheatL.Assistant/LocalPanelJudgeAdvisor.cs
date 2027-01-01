// SPDX-License-Identifier: GPL-3.0-or-later
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace CheatL.Assistant;

public enum PanelJudgeVerdict
{
    LiveCore,
    LivePrimary,
    InitialConfig,
    InactiveZero,
    ShadowOrUi
}

public sealed record PanelJudgeCandidate(
    int Index,
    string FieldKey,
    string OwnerClass,
    string FieldName,
    string ValueType,
    string LiveValue,
    string CurrentLabel);

public sealed record PanelJudgeEntry(
    int Index,
    string FieldKey,
    PanelJudgeVerdict Verdict,
    string? SuggestedZhLabel,
    string ReasonZh);

public sealed record PanelJudgeResult(
    string ModelTag,
    IReadOnlyDictionary<string, PanelJudgeEntry> VerdictsByFieldKey);

/// <summary>
/// Whole-panel live-value judge backed by the resident local 3B/7B model.
/// Evaluates Top-N discovered candidates TOGETHER with their real-time read values in a
/// single loopback JSON request so the model can distinguish live player vitals/currency
/// (e.g. money=5, hp=50) from initial config seeds (startMoney=3), inactive battle-only
/// zeros (MaxHealth=0), and UI/shadow copies.
/// </summary>
public sealed class LocalPanelJudgeAdvisor : IDisposable
{
    readonly HttpClient client;
    readonly bool ownsClient;
    readonly TimeSpan? customTimeout;
    readonly Uri? pinnedEndpoint;
    readonly object gate = new();
    string lastRequestKey = "";
    PanelJudgeResult? cachedResult;
    bool inFlight;

    public LocalPanelJudgeAdvisor(Uri? endpoint = null, HttpMessageHandler? handler = null, TimeSpan? timeout = null)
    {
        if (endpoint != null)
        {
            LocalModelEndpoint.ValidateLoopback(endpoint);
            pinnedEndpoint = endpoint;
        }
        ownsClient = handler == null;
        customTimeout = timeout;
        client = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.Timeout = Timeout.InfiniteTimeSpan;
    }

    Uri CurrentEndpoint() => pinnedEndpoint ?? LocalOllamaRuntime.ActiveEndpoint;

    public PanelJudgeResult? CachedResult
    {
        get { lock (gate) return cachedResult; }
    }

    public void Clear()
    {
        lock (gate)
        {
            lastRequestKey = "";
            cachedResult = null;
            inFlight = false;
        }
    }

    public static int ScoreDeltaForVerdict(PanelJudgeVerdict verdict) => verdict switch
    {
        PanelJudgeVerdict.LiveCore => 10,
        PanelJudgeVerdict.LivePrimary => 6,
        PanelJudgeVerdict.InitialConfig => -28,
        PanelJudgeVerdict.InactiveZero => -22,
        PanelJudgeVerdict.ShadowOrUi => -18,
        _ => 0
    };

    public static string ShortVerdictTag(PanelJudgeVerdict verdict) => verdict switch
    {
        PanelJudgeVerdict.LiveCore => "活体核心",
        PanelJudgeVerdict.LivePrimary => "活体主要",
        PanelJudgeVerdict.InitialConfig => "疑似初始配置",
        PanelJudgeVerdict.InactiveZero => "休眠零值",
        PanelJudgeVerdict.ShadowOrUi => "疑似展示/影子值",
        _ => ""
    };

    public async Task<bool> JudgePendingAsync(
        string engineFamily,
        string genreHint,
        IReadOnlyList<PanelJudgeCandidate> candidates,
        CancellationToken cancellationToken = default,
        string? fewShotMemory = null)
    {
        if (candidates.Count == 0) return false;
        string modelTag = LocalTrainerTranslator.ActiveModel;
        if (string.IsNullOrWhiteSpace(modelTag)) return false;

        string cleanMem = LocalMemoryFewShotBuilder.SanitizeSnippet(fewShotMemory, 320);
        string sig = BuildRequestSignature(modelTag, engineFamily, candidates, cleanMem);
        lock (gate)
        {
            if (inFlight || string.Equals(lastRequestKey, sig, StringComparison.Ordinal))
                return false;
            inFlight = true;
        }

        try
        {
            var result = await JudgeAsync(engineFamily, genreHint, candidates, modelTag, cancellationToken, cleanMem).ConfigureAwait(false);
            lock (gate)
            {
                lastRequestKey = sig;
                if (result != null && result.VerdictsByFieldKey.Count > 0)
                {
                    cachedResult = result;
                    return true;
                }
                return false;
            }
        }
        finally
        {
            lock (gate) inFlight = false;
        }
    }

    public async Task<PanelJudgeResult?> JudgeAsync(
        string engineFamily,
        string genreHint,
        IReadOnlyList<PanelJudgeCandidate> candidates,
        string? modelTagOverride = null,
        CancellationToken cancellationToken = default,
        string? fewShotMemory = null)
    {
        if (candidates.Count == 0) return null;
        string modelTag = !string.IsNullOrWhiteSpace(modelTagOverride) ? modelTagOverride : LocalTrainerTranslator.ActiveModel;
        if (string.IsNullOrWhiteSpace(modelTag)) return null;

        var slice = candidates.Take(24).ToArray();
        var sb = new StringBuilder(1600);
        sb.Append("引擎=").Append(engineFamily).Append(" 品类=").Append(genreHint).Append('\n');
        string cleanMem = LocalMemoryFewShotBuilder.SanitizeSnippet(fewShotMemory, 320);
        if (cleanMem.Length > 0)
            sb.Append(cleanMem).Append('\n');
        foreach (var c in slice)
        {
            sb.Append('[').Append(c.Index).Append("] ")
              .Append(c.OwnerClass).Append('.').Append(c.FieldName)
              .Append(" (").Append(c.ValueType).Append(") = ").Append(c.LiveValue)
              .Append(" | 现名:").Append(c.CurrentLabel).Append('\n');
        }

        try
        {
            var payload = new
            {
                model = modelTag,
                stream = false,
                format = BuildSchema(),
                options = LocalOllamaRuntime.BuildChatOptions(numPredict: 512, seed: 42),
                messages = new object[]
                {
                    new
                    {
                        role = "system",
                        content = "你是游戏数值整页裁判。结合字段名、所属类与实时实读数值，判断每项属于 live_core（仅限玩家实时当前生命/法力/护盾/金钱/货币/核心资源，禁止把 0.01/0.02 类小数攻速暴击加成判为 live_core）、live_primary（有效活体次要属性、倍率、暴击/攻速/护甲增量或次数）、initial_config（开局初始/默认/标准上限配置常量，如 startMoney/initialHealth/StandardMaxHealth）、inactive_zero（未激活或休眠为 0 的字段）还是 shadow_or_ui（纯显示/派生/随机种子/敌方影子）。只针对有把握的条目输出紧凑 JSON，zh_label 写纯中文短名（禁止含“待译”），reason 不超过 14 字。"
                    },
                    new
                    {
                        role = "user",
                        content = sb.ToString()
                    }
                }
            };

            using var chatSlot = await LocalOllamaRuntime.AcquireChatSlotAsync(ownsClient, cancellationToken).ConfigureAwait(false);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(customTimeout ?? LocalOllamaRuntime.EffectiveChatTimeout(modelTag, 18));

            using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(CurrentEndpoint(), "api/chat"))
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            using var resp = await client.SendAsync(req, deadline.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            using var doc = await resp.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: deadline.Token).ConfigureAwait(false);
            if (doc is null || !doc.RootElement.TryGetProperty("message", out var msg)
                || !msg.TryGetProperty("content", out var contentElem))
                return null;

            return ParseAndValidate(contentElem.GetString(), slice, modelTag);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public static PanelJudgeResult? ParseAndValidate(
        string? rawJson,
        IReadOnlyList<PanelJudgeCandidate> candidates,
        string modelTag)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("verdicts", out var arr)
                || arr.ValueKind != JsonValueKind.Array)
                return null;

            var byIndex = candidates.ToDictionary(static c => c.Index);
            var map = new Dictionary<string, PanelJudgeEntry>(StringComparer.Ordinal);
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!item.TryGetProperty("index", out var idxElem) || !idxElem.TryGetInt32(out int idx))
                    continue;
                if (!byIndex.TryGetValue(idx, out var cand)) continue;
                if (!item.TryGetProperty("verdict", out var vElem) || vElem.ValueKind != JsonValueKind.String)
                    continue;
                if (ParseVerdict(vElem.GetString()) is not { } verdict) continue;

                string? label = item.TryGetProperty("zh_label", out var lElem) && lElem.ValueKind == JsonValueKind.String
                    ? CleanLabel(lElem.GetString()) : null;
                if (string.IsNullOrWhiteSpace(label)) label = null;
                string reason = item.TryGetProperty("reason", out var rElem) && rElem.ValueKind == JsonValueKind.String
                    ? CleanShortText(rElem.GetString(), 28) : "";

                map[cand.FieldKey] = new(idx, cand.FieldKey, verdict, label, reason);
            }
            return map.Count > 0 ? new(modelTag, map) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    static PanelJudgeVerdict? ParseVerdict(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "live_core" => PanelJudgeVerdict.LiveCore,
        "live_primary" => PanelJudgeVerdict.LivePrimary,
        "initial_config" => PanelJudgeVerdict.InitialConfig,
        "inactive_zero" => PanelJudgeVerdict.InactiveZero,
        "shadow_or_ui" => PanelJudgeVerdict.ShadowOrUi,
        _ => null
    };

    static string CleanShortText(string? raw, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string trimmed = raw.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return trimmed.Length <= maxLen ? trimmed : trimmed[..maxLen];
    }

    static string? CleanLabel(string? raw)
    {
        string s = CleanShortText(raw, 20);
        if (s.StartsWith("待译", StringComparison.Ordinal))
            s = s[2..].TrimStart(' ', '-', '·', '：', ':');
        if (s.Length == 0 || s is "待译" or "待判断") return null;
        return s;
    }

    static string BuildRequestSignature(string modelTag, string engineFamily, IReadOnlyList<PanelJudgeCandidate> candidates, string fewShotMemory = "")
    {
        var sb = new StringBuilder(256);
        sb.Append(modelTag).Append('|').Append(engineFamily);
        if (fewShotMemory.Length > 0)
            sb.Append("|m:").Append(fewShotMemory.Length).Append(':').Append(StringComparer.Ordinal.GetHashCode(fewShotMemory));
        foreach (var c in candidates.Take(24))
        {
            bool nonZero = double.TryParse(c.LiveValue, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double v) && v != 0;
            sb.Append('|').Append(c.FieldKey).Append(':').Append(nonZero ? '1' : '0');
        }
        return sb.ToString();
    }

    static object BuildSchema() => new
    {
        type = "object",
        additionalProperties = false,
        required = new[] { "verdicts" },
        properties = new
        {
            verdicts = new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    additionalProperties = false,
                    required = new[] { "index", "verdict", "reason" },
                    properties = new
                    {
                        index = new { type = "integer" },
                        verdict = new { type = "string", @enum = new[] { "live_core", "live_primary", "initial_config", "inactive_zero", "shadow_or_ui" } },
                        zh_label = new { type = "string" },
                        reason = new { type = "string" }
                    }
                }
            }
        }
    };

    public void Dispose()
    {
        if (ownsClient) client.Dispose();
    }
}
