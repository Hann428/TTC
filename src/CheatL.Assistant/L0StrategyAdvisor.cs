namespace CheatL.Assistant;

public enum AdvisedActionPolicy { ApplyAndLock, LockOnly, ApplyOnly, ReadOnly }

public sealed record FieldStrategyAdvice(
    string StrategyKind,
    AdvisedActionPolicy? PolicyHint,
    string SuggestedTargetHint,
    string NoteZh)
{
    public string PolicyLabel => PolicyHint switch
    {
        AdvisedActionPolicy.ApplyAndLock => "建议：应用 + 锁定",
        AdvisedActionPolicy.LockOnly => "建议：仅锁定",
        AdvisedActionPolicy.ApplyOnly => "建议：仅应用",
        AdvisedActionPolicy.ReadOnly => "建议：仅读数",
        _ => ""
    };
}

/// <summary>Deterministic advisory matcher over L0 modification strategies. Never grants or expands write permission.</summary>
public static class L0StrategyAdvisor
{
    public static L0ModificationStrategy? FindStaticObservation(L0RankingSnapshot? prior, string strategyKind) =>
        prior?.ModificationStrategies.FirstOrDefault(row => row.TriggerPattern == "static_cluster_review"
            && row.ActionHint == "observe_only" && row.MaterialCount >= 2 && row.StrategyKind == strategyKind);

    public static FieldStrategyAdvice? Match(
        L0RankingSnapshot? prior,
        string engineFamily,
        string genreKey,
        string ownerToken,
        string fieldToken,
        string rawToken,
        string fieldType)
    {
        if (prior == null || prior.ModificationStrategies.Count == 0 || string.IsNullOrWhiteSpace(fieldToken))
            return null;

        L0ModificationStrategy? best = null;
        double bestScore = double.NegativeInfinity;

        foreach (var strategy in prior.ModificationStrategies)
        {
            if (strategy.TriggerPattern == "static_cluster_review") continue;
            if (!MatchesFamily(strategy.EngineFamily, engineFamily)) continue;
            if (!MatchesWildcard(strategy.SubGenre, genreKey) && strategy.SubGenre != "*") continue;
            if (!MatchesToken(strategy.TargetTokenPattern, fieldToken, rawToken)) continue;
            if (!MatchesType(strategy.TargetTypeHint, fieldType)) continue;
            if (!MatchesRoot(strategy.TargetRootHint, ownerToken)) continue;

            double specificity = 0;
            if (strategy.EngineFamily != "*" && string.Equals(strategy.EngineFamily, engineFamily, StringComparison.OrdinalIgnoreCase)) specificity += 30;
            if (strategy.SubGenre != "*" && string.Equals(strategy.SubGenre, genreKey, StringComparison.OrdinalIgnoreCase)) specificity += 20;
            if (!strategy.TargetTokenPattern.Contains('*')) specificity += 25;
            if (!string.IsNullOrEmpty(strategy.TargetRootHint) && strategy.TargetRootHint != "*") specificity += 10;
            double score = specificity + strategy.PriorityWeight * 10 + Math.Min(12, Math.Log2(1d + strategy.MaterialCount));
            if (score > bestScore || (score == bestScore && string.CompareOrdinal(strategy.StrategyKind, best?.StrategyKind) < 0))
            {
                bestScore = score;
                best = strategy;
            }
        }

        if (best == null) return null;
        var (policyHint, targetHint) = InterpretActionHint(best.ActionHint, best.StrategyKind);
        return new(best.StrategyKind, policyHint, targetHint, best.NoteZh);
    }

    static (AdvisedActionPolicy? Policy, string TargetHint) InterpretActionHint(string actionHint, string strategyKind)
    {
        string hint = actionHint.Trim().ToLowerInvariant();
        if (hint == "observe_only") return (AdvisedActionPolicy.ReadOnly, "");
        if (hint == "apply_only") return (AdvisedActionPolicy.ApplyOnly, "");
        string kind = strategyKind.Trim().ToLowerInvariant();
        if (hint.Contains("lock_only", StringComparison.Ordinal) || kind.Contains("lock_only", StringComparison.Ordinal)
            || hint.Contains("freeze", StringComparison.Ordinal) || hint == "set_zero_lock")
            return (AdvisedActionPolicy.LockOnly, hint.Contains("zero", StringComparison.Ordinal) ? "0" : "");
        if (hint.Contains("lock", StringComparison.Ordinal) || kind.Contains("lock", StringComparison.Ordinal))
            return (AdvisedActionPolicy.ApplyAndLock, hint.Contains("zero", StringComparison.Ordinal) ? "0" : "");
        if (hint.Contains("apply", StringComparison.Ordinal) || hint.Contains("set", StringComparison.Ordinal)
            || hint.Contains("add", StringComparison.Ordinal))
            return (AdvisedActionPolicy.ApplyAndLock, "");
        return (null, "");
    }

    static bool MatchesFamily(string pattern, string engineFamily)
    {
        if (string.IsNullOrWhiteSpace(pattern) || pattern == "*") return true;
        if (string.Equals(pattern, engineFamily, StringComparison.OrdinalIgnoreCase)) return true;
        return (engineFamily.StartsWith("unity", StringComparison.OrdinalIgnoreCase) && pattern.Equals("unity", StringComparison.OrdinalIgnoreCase))
            || (engineFamily.StartsWith("godot", StringComparison.OrdinalIgnoreCase) && pattern.Equals("godot", StringComparison.OrdinalIgnoreCase))
            || ((engineFamily.StartsWith("unreal", StringComparison.OrdinalIgnoreCase)
                    || engineFamily.Equals("ue3", StringComparison.OrdinalIgnoreCase)
                    || engineFamily.Equals("ue4", StringComparison.OrdinalIgnoreCase)
                    || engineFamily.Equals("ue5", StringComparison.OrdinalIgnoreCase))
                && pattern.Equals("unreal", StringComparison.OrdinalIgnoreCase))
            || (engineFamily.Equals("goldsrc", StringComparison.OrdinalIgnoreCase) && pattern.Equals("source", StringComparison.OrdinalIgnoreCase))
            || ((engineFamily.Equals("xna", StringComparison.OrdinalIgnoreCase) || engineFamily.Equals("fna", StringComparison.OrdinalIgnoreCase))
                && pattern.Equals("monogame", StringComparison.OrdinalIgnoreCase))
            || (engineFamily.StartsWith("dotnet", StringComparison.OrdinalIgnoreCase) && pattern.Equals("dotnet_clr", StringComparison.OrdinalIgnoreCase));
    }

    static bool MatchesRoot(string pattern, string ownerToken) =>
        string.IsNullOrWhiteSpace(pattern) || pattern == "*"
        || !string.IsNullOrEmpty(ownerToken) && MatchesWildcard(pattern, ownerToken);

    static bool MatchesType(string typeHint, string fieldType)
    {
        if (string.IsNullOrWhiteSpace(typeHint) || typeHint == "*") return true;
        string normalized = typeHint.Trim().ToLowerInvariant();
        return normalized switch
        {
            "bool" => fieldType == "Bool",
            "int" or "integer" => fieldType is "Byte" or "SByte" or "Int16" or "UInt16" or "Int32" or "UInt32" or "Int64" or "UInt64",
            "float" or "number" or "scalar" => fieldType is "Byte" or "SByte" or "Int16" or "UInt16" or "Int32" or "UInt32" or "Int64" or "UInt64" or "Float32" or "Float64",
            _ => string.Equals(normalized, fieldType, StringComparison.OrdinalIgnoreCase)
        };
    }

    static bool MatchesToken(string pattern, string fieldToken, string rawToken)
    {
        if (string.IsNullOrWhiteSpace(pattern) || pattern == "*") return false;
        foreach (string part in pattern.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (MatchesWildcard(part, fieldToken) || (!string.IsNullOrEmpty(rawToken) && MatchesWildcard(part, rawToken)))
                return true;
        }
        return false;
    }

    internal static bool MatchesWildcard(string pattern, string candidate)
    {
        if (pattern == "*") return true;
        if (!pattern.Contains('*')) return string.Equals(pattern, candidate, StringComparison.OrdinalIgnoreCase);
        bool starts = pattern.StartsWith('*');
        bool ends = pattern.EndsWith('*');
        string core = pattern.Trim('*');
        if (core.Length == 0) return true;
        if (starts && ends) return candidate.Contains(core, StringComparison.OrdinalIgnoreCase);
        if (starts) return candidate.EndsWith(core, StringComparison.OrdinalIgnoreCase);
        if (ends) return candidate.StartsWith(core, StringComparison.OrdinalIgnoreCase);
        int star = pattern.IndexOf('*');
        return candidate.Length >= pattern.Length - 1
            && candidate.StartsWith(pattern[..star], StringComparison.OrdinalIgnoreCase)
            && candidate.EndsWith(pattern[(star + 1)..], StringComparison.OrdinalIgnoreCase);
    }
}
