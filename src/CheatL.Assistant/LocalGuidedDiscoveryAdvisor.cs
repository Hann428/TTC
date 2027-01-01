// SPDX-License-Identifier: GPL-3.0-or-later
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace CheatL.Assistant;

public sealed record GuidedDiscoveryInput(
    string EngineFamily,
    string SchemaPromptText,
    IReadOnlySet<string> KnownClassNames,
    IReadOnlySet<string> KnownFieldNames,
    IReadOnlySet<string> KnownWrapperNames,
    string? FewShotMemory = null);

public sealed record GuidedDiscoveryPlan(
    IReadOnlyList<string> PriorityClasses,
    IReadOnlyList<string> PriorityFields,
    IReadOnlyList<string> CustomWrapperClasses,
    string Rationale,
    bool FromLocalModel);

/// <summary>
/// Pre-discovery local 3B/7B guided-discovery advisor.
/// Given a compact static class-graph summary (zero process memory, zero user data),
/// asks the resident local model to pick the highest-value gameplay classes, fields, and
/// custom scalar wrapper classes to prioritize during discovery, strictly grounded against
/// symbols present in the static schema (zero hallucinations).
/// </summary>
public sealed class LocalGuidedDiscoveryAdvisor : IDisposable
{
    readonly HttpClient client;
    readonly bool ownsClient;
    readonly Uri? pinnedEndpoint;

    public LocalGuidedDiscoveryAdvisor(Uri? endpoint = null, HttpMessageHandler? handler = null, TimeSpan? timeout = null)
    {
        if (endpoint != null)
        {
            LocalModelEndpoint.ValidateLoopback(endpoint);
            pinnedEndpoint = endpoint;
        }
        ownsClient = handler == null;
        client = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.Timeout = timeout ?? TimeSpan.FromSeconds(18);
    }

    Uri CurrentEndpoint() => pinnedEndpoint ?? LocalOllamaRuntime.ActiveEndpoint;

    public async Task<GuidedDiscoveryPlan?> AdviseAsync(GuidedDiscoveryInput input, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(input.SchemaPromptText) || input.KnownClassNames.Count == 0)
            return null;

        string modelTag = LocalTrainerTranslator.ActiveModel;
        if (string.IsNullOrWhiteSpace(modelTag)) return null;

        try
        {
            var payload = new
            {
                model = modelTag,
                stream = false,
                format = BuildSchema(),
                options = LocalOllamaRuntime.BuildChatOptions(numPredict: 384, seed: 42),
                messages = new object[]
                {
                    new
                    {
                        role = "system",
                        content = "你是游戏内存发现指挥官。仅从输入摘要的 CLASSES 和 WRAPPERS 中挑选最可能存放玩家实时核心数值（生命、最大生命、金钱/货币、法力、体力、资源、刷新次数）的条目：\n- priority_classes：最多 5 个类名（禁止选 UI/Audio/Debug）\n- priority_fields：最多 8 个字段名（禁止选 start*/initial*/seed/debug）\n- wrapper_classes：最多 4 个自定义单值包装类名\n- rationale：15字以内简短总结\n严格输出紧凑单行 JSON，禁止重复项，禁止编造不存在的名称。"
                    },
                    new
                    {
                        role = "user",
                        content = BuildUserPrompt(input)
                    }
                }
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(CurrentEndpoint(), "api/chat"))
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            using var resp = await client.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            using var doc = await resp.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken).ConfigureAwait(false);
            if (doc is null || !doc.RootElement.TryGetProperty("message", out var msg)
                || !msg.TryGetProperty("content", out var contentElem))
                return null;

            string? rawJson = contentElem.GetString();
            return ParseAndValidatePlan(rawJson, input);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public static GuidedDiscoveryPlan? ParseAndValidatePlan(string? rawJson, GuidedDiscoveryInput input)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var classes = FilterGrounded(root, "priority_classes", input.KnownClassNames, 12);
            var fields = FilterGrounded(root, "priority_fields", input.KnownFieldNames, 20);
            var wrappers = FilterGrounded(root, "wrapper_classes", input.KnownWrapperNames, 8);
            string rationale = root.TryGetProperty("rationale", out var r) && r.ValueKind == JsonValueKind.String
                ? Truncate(r.GetString() ?? "", 96) : "";

            if (classes.Count == 0 && fields.Count == 0 && wrappers.Count == 0)
                return null;

            return new(classes, fields, wrappers, rationale, FromLocalModel: true);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    static List<string> FilterGrounded(JsonElement root, string prop, IReadOnlySet<string> allowed, int limit)
    {
        var result = new List<string>(limit);
        if (!root.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return result;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            string s = (item.GetString() ?? "").Trim();
            int brace = s.IndexOf('{');
            if (brace > 0) s = s[..brace].Trim();
            if (s.Length == 0 || s.Length > 128) continue;
            // Allow matching either full name or simple class/field name from the verified static schema
            string simple = s.Contains('.', StringComparison.Ordinal) ? s[(s.LastIndexOf('.') + 1)..] : s;
            if ((allowed.Contains(s) || allowed.Contains(simple)) && seen.Add(simple))
            {
                result.Add(allowed.Contains(s) ? s : simple);
                if (result.Count >= limit) break;
            }
        }
        return result;
    }

    static object BuildSchema() => new
    {
        type = "object",
        additionalProperties = false,
        required = new[] { "priority_classes", "priority_fields", "wrapper_classes", "rationale" },
        properties = new
        {
            priority_classes = new { type = "array", items = new { type = "string" }, maxItems = 8 },
            priority_fields = new { type = "array", items = new { type = "string" }, maxItems = 12 },
            wrapper_classes = new { type = "array", items = new { type = "string" }, maxItems = 6 },
            rationale = new { type = "string" }
        }
    };

    static string BuildUserPrompt(GuidedDiscoveryInput input)
    {
        string mem = LocalMemoryFewShotBuilder.SanitizeSnippet(input.FewShotMemory, 320);
        return mem.Length > 0
            ? $"引擎：{input.EngineFamily}\n{mem}\n{input.SchemaPromptText}"
            : $"引擎：{input.EngineFamily}\n{input.SchemaPromptText}";
    }

    static string Truncate(string s, int max) => s.Length <= max ? s.Trim() : s[..max].Trim();

    public void Dispose()
    {
        if (ownsClient) client.Dispose();
    }
}
