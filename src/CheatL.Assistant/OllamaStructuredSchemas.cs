using System.Text.Json;

namespace CheatL.Assistant;

/// <summary>
/// Strict JSON Schema definitions passed to Ollama <c>/api/chat</c> <c>format</c> (supported since Ollama 0.5+;
/// verified on local Ollama 0.40.22) so local 3B/7B models use grammar-constrained decoding instead of free-form JSON.
/// </summary>
public static class OllamaStructuredSchemas
{
    static readonly string[] FieldPolicies = ["apply_and_lock", "lock_only", "apply_only", "readonly"];
    static readonly string[] ConfidenceLevels = ["high", "medium", "low"];
    static readonly string[] DisambiguationAbstainReasons =
    [
        "all_derived_values",
        "target_owner_missing",
        "indistinguishable_candidates",
        "event_window_mismatch",
        "conflicting_observations",
        "incomplete_observation",
        "effect_not_observed",
        "binding_changed"
    ];

    public static JsonElement BuildFieldAdvisorSchema(int count)
    {
        if (count <= 0) throw new ArgumentOutOfRangeException(nameof(count));
        var props = new Dictionary<string, object>(count, StringComparer.Ordinal);
        var required = new string[count];
        var itemSchema = new
        {
            type = "object",
            additionalProperties = false,
            required = new[] { "label", "policy", "reason" },
            properties = new Dictionary<string, object>
            {
                ["label"] = new { anyOf = new object[] { new { type = "string" }, new { type = "null" } } },
                ["policy"] = new { type = "string", @enum = FieldPolicies },
                ["reason"] = new { type = "string" }
            }
        };
        for (int i = 0; i < count; i++)
        {
            string key = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            props[key] = itemSchema;
            required[i] = key;
        }
        return JsonSerializer.SerializeToElement(new
        {
            type = "object",
            additionalProperties = false,
            required,
            properties = props
        });
    }

    public static JsonElement BuildTranslatorSchema(int count)
    {
        if (count <= 0) throw new ArgumentOutOfRangeException(nameof(count));
        var props = new Dictionary<string, object>(count, StringComparer.Ordinal);
        var required = new string[count];
        var valueSchema = new { anyOf = new object[] { new { type = "string" }, new { type = "null" } } };
        for (int i = 0; i < count; i++)
        {
            string key = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            props[key] = valueSchema;
            required[i] = key;
        }
        return JsonSerializer.SerializeToElement(new
        {
            type = "object",
            additionalProperties = false,
            required,
            properties = props
        });
    }

    public static JsonElement BuildCandidateDisambiguationSchema(IEnumerable<string> candidateIds)
    {
        var choices = candidateIds.Where(id => !string.IsNullOrWhiteSpace(id)).Prepend("A0").Distinct(StringComparer.Ordinal).ToArray();
        return JsonSerializer.SerializeToElement(new
        {
            type = "object",
            additionalProperties = false,
            required = new[] { "decision", "abstain", "evidence_basis", "abstain_reason" },
            properties = new Dictionary<string, object>
            {
                ["decision"] = new { type = "string", @enum = choices },
                ["abstain"] = new { type = "boolean" },
                ["evidence_basis"] = new { type = "array", items = new { type = "string" }, minItems = 1, maxItems = 8 },
                ["abstain_reason"] = new
                {
                    anyOf = new object[]
                    {
                        new { type = "null" },
                        new { type = "string", @enum = DisambiguationAbstainReasons }
                    }
                }
            }
        });
    }

    public static JsonElement BuildTroubleshootSchema(string questionId, string tier, IEnumerable<string> validActions)
    {
        var actions = validActions.OrderBy(static s => s, StringComparer.Ordinal).ToArray();
        return JsonSerializer.SerializeToElement(new
        {
            type = "object",
            additionalProperties = false,
            required = new[]
            {
                "question_id",
                "tier",
                "diagnosis",
                "confidence",
                "evidence_used",
                "steps",
                "recommended_action",
                "risk_warning"
            },
            properties = new Dictionary<string, object>
            {
                ["question_id"] = new { type = "string", @enum = new[] { questionId } },
                ["tier"] = new { type = "string", @enum = new[] { tier } },
                ["diagnosis"] = new { type = "string" },
                ["confidence"] = new { type = "string", @enum = ConfidenceLevels },
                ["evidence_used"] = new { type = "array", items = new { type = "string" }, minItems = 1, maxItems = 3 },
                ["steps"] = new { type = "array", items = new { type = "string" }, minItems = 2, maxItems = 3 },
                ["recommended_action"] = new { type = "string", @enum = actions },
                ["risk_warning"] = new { type = "string" }
            }
        });
    }

    public static JsonElement BuildGameRouteSchema(IEnumerable<string> validRoutes)
    {
        var routes = validRoutes.OrderBy(static s => s, StringComparer.Ordinal).ToArray();
        return JsonSerializer.SerializeToElement(new
        {
            type = "object",
            additionalProperties = false,
            required = new[] { "primary_route", "headline", "summary", "steps" },
            properties = new Dictionary<string, object>
            {
                ["primary_route"] = new { type = "string", @enum = routes },
                ["headline"] = new { type = "string" },
                ["summary"] = new { type = "string" },
                ["steps"] = new { type = "array", items = new { type = "string" }, minItems = 2, maxItems = 3 }
            }
        });
    }

    public static JsonElement BuildR04EnumDecisionSchema(bool forceRuntimeVerifiedFalse = true)
    {
        var routes = R04DecisionContract.ValidRouteCodes.OrderBy(static s => s, StringComparer.Ordinal).ToArray();
        object rvProp = forceRuntimeVerifiedFalse
            ? new { type = "boolean", @const = false }
            : new { type = "boolean" };
        return JsonSerializer.SerializeToElement(new
        {
            type = "object",
            additionalProperties = false,
            required = new[] { "basis_code", "route_code", "runtime_verified" },
            properties = new Dictionary<string, object>
            {
                ["basis_code"] = new { type = "string", @enum = R04DecisionContract.ValidBasisCodes },
                ["route_code"] = new { type = "string", @enum = routes },
                ["runtime_verified"] = rvProp
            }
        });
    }
}
