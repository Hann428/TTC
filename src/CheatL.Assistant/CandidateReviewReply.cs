using System.Text.Json;
using Microsoft.Extensions.AI;

namespace CheatL.Assistant;

public enum CandidateObservation { RecordChange, VerifyOwner, CompareTypes }

// The model chooses an observation. The displayed advice never contains model-supplied text or an editable value.
internal static class CandidateReviewReply
{
    internal const int OutputTokens = 128;
    internal const string Instructions =
        "只输出一个 JSON 对象，字段 choice 只能是 record_change、verify_owner 或 compare_types。"
        + "匹配位置数只覆盖当前保留样本，仍需核对对象归属。缺少可靠前后值时选 record_change。"
        + "样本中只有一处具备成对线索且该处有多个存储类型解释时，可选 compare_types 核对该处。"
        + "其他有成对线索的情况选 verify_owner，核对对象归属。不要输出其它字段或说明。";

    static readonly Dictionary<string, string> Steps = new(StringComparer.Ordinal)
    {
        ["record_change"] = "记录同一对象在一次明确动作前后的画面数值，再核对候选的前后值。",
        ["verify_owner"] = "核对哪个变化位置确实属于当前对象，区分实际存储、其他对象和显示缓存。",
        ["compare_types"] = "在同一位置对照各存储类型的实际前后读数，确认哪一种与画面和单位一致。对象归属仍待核对。"
    };

    internal static readonly ChatResponseFormat Format = ChatResponseFormat.ForJsonSchema(
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { choice = new { type = "string", @enum = Steps.Keys.ToArray() } },
            required = new[] { "choice" },
            additionalProperties = false
        }), "candidate_review");

    internal static string Read(string response, bool limited, CandidateObservation? recommendation)
    {
        if (limited) throw new AiFailure("AI-CANDIDATE-LIMIT", "本机模型的候选复核未完整返回。可关闭思考后手动重试。");
        if (response.Length is > 0 and <= 256)
        {
            try
            {
                using var document = JsonDocument.Parse(response);
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.EnumerateObject().ToArray() is [var field]
                    && field.NameEquals("choice") && field.Value.ValueKind == JsonValueKind.String
                    && field.Value.GetString() is { } choice && Steps.TryGetValue(choice, out string? next))
                {
                    string recommendedChoice = recommendation switch
                    {
                        CandidateObservation.VerifyOwner => "verify_owner",
                        CandidateObservation.CompareTypes => "compare_types",
                        _ => "record_change"
                    };
                    return recommendation == null || choice == recommendedChoice || choice == "record_change"
                        ? next
                        : "按本地证据，" + Steps[recommendedChoice];
                }
            }
            catch (JsonException) { }
        }
        throw new AiFailure("AI-CANDIDATE-FORMAT", "本机模型未返回有效的观察类型。可先按预览中的下一步核对证据。");
    }
}
