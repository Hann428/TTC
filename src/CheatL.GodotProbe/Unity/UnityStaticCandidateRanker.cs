// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core;

namespace CheatL.GodotProbe.Unity;

public sealed record UnityStaticPrior(string ConceptId, string Role, double Confidence);

public sealed record UnityStaticCandidate(string OwnerType, string DeclaringType, string FieldName,
    string? ScalarType, int? RuntimeTypeIndex, int Score, string SuggestedLabel, string Evidence)
{
    public bool ResolvedRuntimeStorage => false;
}

public static class UnityStaticCandidateRanker
{
    public const int MaximumResults = 256;

    // The optional lookup can project an already loaded L0 snapshot without a probe dependency
    // on its database or transport. Its score carries no runtime binding or action authority.
    public static IReadOnlyList<UnityStaticCandidate> Rank(UnityMetadataSummary metadata, int topN = 32,
        Func<string, string, UnityStaticPrior?>? lookup = null)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (topN is < 0 or > MaximumResults) throw new ArgumentOutOfRangeException(nameof(topN));
        if (topN == 0 || metadata.Status != UnityMetadataStatus.Parsed) return [];

        var best = new SortedSet<UnityStaticCandidate>(CandidateOrder);
        foreach (var owner in metadata.CandidateTypes)
        {
            string ownerName = owner.FullName;
            foreach (var field in owner.Fields)
            {
                if (field.IsStatic == true || field.IsLiteral == true || field.IsReadOnly == true) continue;
                string? scalar = field.ValueType switch
                {
                    "Boolean" or "Byte" or "SByte" or "Int16" or "UInt16" or "Int32" or "UInt32" or "Int64" or "UInt64" or "Single" or "Double" => field.ValueType,
                    _ => null
                };
                bool hasScalarDeclaration = scalar != null;
                if (!hasScalarDeclaration && (field.ValueType != null || field.TypeIndex == null)) continue;

                var prior = lookup?.Invoke(ownerName, field.Name);
                var concept = prior is { ConceptId.Length: > 0 }
                    && FeatureVocabulary.Concepts.TryGetValue(prior.ConceptId, out var term) ? term : null;
                double confidence = prior != null && double.IsFinite(prior.Confidence) ? Math.Clamp(prior.Confidence, 0, 1) : 0;
                bool matchedPrior = concept != null && confidence > 0 && prior?.Role is "core" or "primary" or "secondary";
                string name = EngineFieldNames.GameplayToken(field.Name) is "timescale" or "gametimescale" or "simulationtimescale"
                    ? "推测：游戏速度" : TrainerCatalog.ChineseTitle(new(field.Name, "", scalar ?? ""));
                bool recognized = name.StartsWith("推测：", StringComparison.Ordinal);
                if (!hasScalarDeclaration && !recognized && !matchedPrior) continue;

                int points = (hasScalarDeclaration ? 22 : 0) + (recognized ? 25 : 0);
                if (matchedPrior)
                    points += (int)Math.Round(confidence * (prior!.Role == "core" ? 25 : 15));
                if (prior?.Role == "noise" && confidence >= 0.75) points -= 20;
                if (EngineFieldNames.Normalize(owner.Name).Contains("player", StringComparison.Ordinal)) points += 6;
                var candidate = new UnityStaticCandidate(ownerName, field.DeclaringType ?? ownerName, field.Name,
                    scalar, field.TypeIndex, points, matchedPrior ? "推测：" + concept!.Label : recognized ? name : "待判断",
                    hasScalarDeclaration ? "static_scalar_declaration" : "unresolved_runtime_type_index");
                if (best.Count == topN && CandidateOrder.Compare(candidate, best.Max!) >= 0) continue;
                if (best.Add(candidate) && best.Count > topN) best.Remove(best.Max!);
            }
        }
        return Array.AsReadOnly(best.ToArray());
    }

    static readonly IComparer<UnityStaticCandidate> CandidateOrder = Comparer<UnityStaticCandidate>.Create((a, b) =>
    {
        int score = b.Score.CompareTo(a.Score);
        if (score != 0) return score;
        int owner = string.CompareOrdinal(a.OwnerType, b.OwnerType);
        if (owner != 0) return owner;
        int declaration = string.CompareOrdinal(a.DeclaringType, b.DeclaringType);
        if (declaration != 0) return declaration;
        return string.CompareOrdinal(a.FieldName, b.FieldName);
    });
}
