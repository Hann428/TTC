namespace CheatL.Assistant;

/// <summary>
/// Confidence-gated fusion between deterministic L0 Priors and local 3B/7B <see cref="LocalFieldAdvisor"/>.
/// Grounded in the 2026-12-18 zero-leakage 60-game real-corpus A/B ranking experiment:
/// strong L0 Prior hits are never overridden by local LLM advice (zero regression + 60-80% fewer LLM calls),
/// while unseen or weak-prior fields receive bounded ranking boosts/demotions from local model semantics.
/// </summary>
public static class LocalRankingFusion
{
    public const double StrongPriorSkipConfidence = 0.75;
    public const double StrongPriorNoOverrideConfidence = 0.65;

    /// <summary>
    /// Decide whether a candidate field should be queued for local LLM <see cref="LocalFieldAdvisor"/> inference.
    /// Strong L0 semantic + strategy hits skip LLM inference entirely.
    /// </summary>
    public static bool ShouldConsultLocalAdvisor(
        bool hasStrongL0Semantics,
        double priorConfidence,
        bool hasL0StrategyAdvice)
    {
        if (hasStrongL0Semantics && priorConfidence >= StrongPriorSkipConfidence && hasL0StrategyAdvice)
            return false;
        return true;
    }

    /// <summary>
    /// Compute a bounded ranking score adjustment from local 3B/7B <see cref="FieldPolicyAdvice"/>.
    /// Always returns 0 when deterministic L0 semantics are already high-confidence so strong priors
    /// are never overridden.
    /// </summary>
    public static int ComputeGatedRankDelta(
        bool hasStrongL0Semantics,
        double priorConfidence,
        FieldPolicyAdvice? advice)
    {
        if (advice is null) return 0;
        if (hasStrongL0Semantics && priorConfidence >= StrongPriorNoOverrideConfidence)
            return 0;

        bool hasLabel = !string.IsNullOrWhiteSpace(advice.Label);
        return advice.RecommendedPolicy switch
        {
            AdvisedActionPolicy.ApplyAndLock => hasLabel ? 10 : 5,
            AdvisedActionPolicy.LockOnly => hasLabel ? 7 : 3,
            AdvisedActionPolicy.ApplyOnly => hasLabel ? 4 : 1,
            AdvisedActionPolicy.ReadOnly => hasLabel ? -8 : -14,
            _ => 0
        };
    }
}
