// SPDX-License-Identifier: GPL-3.0-or-later
using System.Security.Cryptography;
using System.Text;

namespace CheatL.Assistant;

public sealed record MemoryFewShotContext(
    string PromptSnippet,
    string CacheTag,
    int ExampleCount);

/// <summary>
/// Builds a compact, strictly desensitized, token-budgeted RAG Few-Shot memory block from the
/// user's local verified experience store (zero extra VRAM, zero raw addresses or game names).
/// Works identically for local 3B/7B models and future online/cloud model endpoints.
/// </summary>
public static class LocalMemoryFewShotBuilder
{
    public static readonly MemoryFewShotContext Empty = new("", "", 0);

    public static MemoryFewShotContext Build(
        LocalExperienceStore? store,
        string? fingerprintId,
        string engineFamily,
        IReadOnlyCollection<string>? candidateTokens = null,
        int maxItems = 5,
        int maxChars = 420,
        int maxTokens = 640)
    {
        if (store is null || string.IsNullOrWhiteSpace(engineFamily))
            return Empty;
        var examples = store.QueryFewShotExamples(fingerprintId, engineFamily, candidateTokens, maxItems);
        return FormatExamples(examples, maxChars, maxTokens);
    }

    public static MemoryFewShotContext FormatExamples(
        IReadOnlyList<FewShotMemoryExample> examples,
        int maxChars = 420,
        int maxTokens = 640)
    {
        if (examples is null || examples.Count == 0)
            return Empty;
        // A byte-fallback tokenizer can use at most one token per UTF-8 byte in this fragment.
        // Include the header and only append complete examples. No model or tokenizer is loaded.
        int budget = Math.Clamp(maxChars, 0, 640);
        int remaining = Math.Clamp(maxTokens, 0, 640);
        const string header = "本机已验经验参考:";
        var sb = new StringBuilder(Math.Min(budget + 32, 512));
        sb.Append(header);
        remaining -= Encoding.UTF8.GetByteCount(header);
        if (budget <= header.Length || remaining <= 0) return Empty;
        int included = 0;

        foreach (var ex in examples)
        {
            if (!LocalTrainerTranslator.IsSymbol(ex.OwnerToken) || !LocalTrainerTranslator.IsSymbol(ex.FieldToken))
                continue;
            bool negative = ex.FailureCount > ex.SuccessCount
                || ex.AntiSnapbackMethod is "snapback_observed" or "user_ineffective";
            string sign = negative ? "-" : "+";
            string scope = ex.SameGameMatch ? "同游" : "同引擎";
            string label = SanitizeShortLabel(ex.DisplayLabel);
            string methodTag = ex.AntiSnapbackMethod switch
            {
                "lock" or "veh_guard" => "宜锁",
                "snapback_observed" => "易回弹",
                "user_ineffective" => "实测无效",
                _ => negative ? "慎改" : "可改"
            };
            string vtype = LocalTrainerTranslator.IsKnownFieldType(ex.ValueType) ? ex.ValueType : "Scalar";
            string entry = label.Length > 0
                ? $" [{sign}{scope}]{ex.OwnerToken}.{ex.FieldToken}({vtype})={label}({methodTag});"
                : $" [{sign}{scope}]{ex.OwnerToken}.{ex.FieldToken}({vtype})({methodTag});";

            int bytes = Encoding.UTF8.GetByteCount(entry);
            if (sb.Length + entry.Length > budget || bytes > remaining)
                continue;
            remaining -= bytes;
            sb.Append(entry);
            included++;
        }

        if (included == 0)
            return Empty;

        string snippet = sb.ToString().TrimEnd(';');
        string tag = ComputeShortTag(snippet);
        return new MemoryFewShotContext(snippet, tag, included);
    }

    public static string SanitizeSnippet(string? raw, int maxChars = 320)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        int limit = Math.Clamp(maxChars, 0, 640);
        var sb = new StringBuilder(Math.Min(raw.Length, limit));
        foreach (char c in raw)
        {
            if (sb.Length >= limit) break;
            if (char.IsControl(c) || c is '{' or '}' or '"' or '\\' or '`') continue;
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    static string SanitizeShortLabel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.IndexOfAny(['/', '\\', ':', '@']) >= 0) return "";
        string s = raw.Trim();
        if (s.StartsWith("推测：", StringComparison.Ordinal))
            s = s[3..].Trim();
        var sb = new StringBuilder(Math.Min(s.Length, 16));
        foreach (char c in s)
        {
            if (sb.Length >= 14) break;
            if (char.IsControl(c) || c is '{' or '}' or '"' or '\'' or ';' or '[' or ']' or '(' or ')' or '\\' or '`') continue;
            sb.Append(c);
        }
        string cleaned = sb.ToString().Trim();
        return LocalTrainerTranslator.IsTrainerLabel(cleaned) ? cleaned : "";
    }

    static string ComputeShortTag(string text)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash)[..8].ToLowerInvariant();
    }
}
