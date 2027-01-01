namespace CheatL.Assistant;

/// <summary>
/// Shared runtime coordination for all loopback local Ollama advisors (FieldAdvisor, TrainerTranslator,
/// GameRouteAdvisor, CandidateDisambiguator, TroubleshootAdvisor, and R04Advisor):
/// - Auto-discovers loopback port (prefers dedicated 11435, seamlessly attaches to already-running user 11434)
/// - Resolves the newest compatible installed model tag for any tier (v8.0 -> v7.2 -> v7.0 -> v6.9 -> qwen2.5)
/// - Propagates hardware-adaptive <c>num_gpu=0</c> pure-CPU mode so integrated/low-VRAM GPUs never OOM.
/// </summary>
public static class LocalOllamaRuntime
{
    public static readonly Uri ManagedPortEndpoint = new("http://127.0.0.1:11435/");
    public static readonly Uri StandardPortEndpoint = new("http://127.0.0.1:11434/");

    static Uri activeEndpoint = ManagedPortEndpoint;
    static int forcePureCpu;
    static readonly SemaphoreSlim LoopbackChatGate = new(1, 1);

    /// <summary>
    /// Serializes live loopback Ollama <c>/api/chat</c> calls so single-GPU resident 3B/7B models
    /// never queue concurrent requests from route-advisor, panel-judge, translator, and field-advisor
    /// into false per-request timeouts (<c>AI 暂停 · T0</c>).
    /// Unit tests using custom fake HTTP handlers bypass this global gate.
    /// </summary>
    public static async Task<IDisposable> AcquireChatSlotAsync(bool useGlobalGate, CancellationToken cancellationToken)
    {
        if (!useGlobalGate) return NoopLease.Instance;
        await LoopbackChatGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new SemaphoreLease(LoopbackChatGate);
    }

    public static TimeSpan EffectiveChatTimeout(string? modelTag, int baseSeconds = 18)
    {
        bool is7B = !string.IsNullOrWhiteSpace(modelTag)
            && modelTag.Contains("7b", StringComparison.OrdinalIgnoreCase);
        return TimeSpan.FromSeconds(is7B ? Math.Max(baseSeconds, 26) : baseSeconds);
    }

    sealed class NoopLease : IDisposable
    {
        internal static readonly NoopLease Instance = new();
        public void Dispose() { }
    }

    sealed class SemaphoreLease(SemaphoreSlim gate) : IDisposable
    {
        int released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
                gate.Release();
        }
    }

    public static Uri ActiveEndpoint
    {
        get => Volatile.Read(ref activeEndpoint);
        set
        {
            if (value == null) return;
            LocalModelEndpoint.ValidateLoopback(value);
            Volatile.Write(ref activeEndpoint, value);
        }
    }

    public static bool ForcePureCpu
    {
        get => Volatile.Read(ref forcePureCpu) != 0;
        set => Volatile.Write(ref forcePureCpu, value ? 1 : 0);
    }

    public static object BuildChatOptions(int numPredict, int? seed = null, bool? forcePureCpuOverride = null)
    {
        bool pureCpu = forcePureCpuOverride ?? ForcePureCpu;
        if (pureCpu)
        {
            return seed is int s
                ? new { temperature = 0, num_predict = numPredict, num_gpu = 0, seed = s }
                : new { temperature = 0, num_predict = numPredict, num_gpu = 0 };
        }
        return seed is int s2
            ? new { temperature = 0, num_predict = numPredict, seed = s2 }
            : new { temperature = 0, num_predict = numPredict };
    }

    /// <summary>
    /// Ordered candidate tags per tier (newest proven Cheat L release first, then earlier verified tags,
    /// then standard local Qwen2.5 fallback).
    /// </summary>
    public static readonly IReadOnlyDictionary<LocalAiTier, string[]> TierTagCandidates =
        new Dictionary<LocalAiTier, string[]>
        {
            [LocalAiTier.Enhanced7B] =
            [
                "cheatl-qwen25-7b-sftv100-dpo-q28:q4_K_M",
                "cheatl-qwen25-7b-sftv100-q28:q4_K_M",
                "cheatl-qwen25-7b-sftv96-dpo-q28:q4_K_M",
                "cheatl-qwen25-7b-sftv912-dpo-q28:q4_K_M",
                "cheatl-qwen25-7b-sftv912-q28:q4_K_M",
                "cheatl-qwen25-7b-sftv96-q28:q4_K_M",
                "cheatl-qwen25-7b-sftv80-q28:q4_K_M",
                "cheatl-qwen25-7b-sftv72-dpo-q28:q4_K_M",
                "cheatl-qwen25-7b-sftv72-q28:q4_K_M",
                "cheatl-qwen25-7b-sftv70-q28:q4_K_M",
                "cheatl-qwen25-7b-sftv69-q28:q4_K_M",
                "cheatl-qwen25-7b-sftv67-q28:q4_K_M",
                "qwen2.5:7b-instruct-q4_K_M",
                "qwen2.5:7b",
                "qwen2.5:7b-instruct"
            ],
            [LocalAiTier.Light3B] =
            [
                "cheatl-qwen25-3b-sftv100-q10:q4_K_M",
                "cheatl-qwen25-3b-sftv96-q10:q4_K_M",
                "cheatl-qwen25-3b-sftv911-q10:q4_K_M",
                "cheatl-qwen25-3b-sftv80-q10:q4_K_M",
                "cheatl-qwen25-3b-sftv72-q10:q4_K_M",
                "cheatl-qwen25-3b-sftv70-q10:q4_K_M",
                "cheatl-qwen25-3b-sftv69-q10:q4_K_M",
                "cheatl-qwen25-3b-sftv67-q10:q4_K_M",
                "qwen2.5:3b-instruct-q4_K_M",
                "qwen2.5:3b",
                "qwen2.5:3b-instruct"
            ]
        };

    /// <summary>
    /// Resolve the best actually-installed Ollama tag for <paramref name="requestedTier"/>.
    /// When <paramref name="allowSafeDowngrade"/> is true (Auto-Adapt mode), gracefully downgrades
    /// downward (7B -&gt; 3B -&gt; null/T0) if the preferred tier isn't installed locally,
    /// and NEVER upgrades a lower-spec machine into a heavier tier.
    /// </summary>
    public static (LocalAiTier ResolvedTier, string? ModelTag) ResolveInstalledModel(
        LocalAiTier requestedTier,
        IReadOnlySet<string> installedTags,
        bool allowSafeDowngrade = true)
    {
        if (requestedTier == LocalAiTier.ZeroModelT0 || installedTags.Count == 0)
            return (LocalAiTier.ZeroModelT0, null);

        LocalAiTier[] searchOrder = requestedTier switch
        {
            LocalAiTier.Enhanced7B => allowSafeDowngrade
                ? [LocalAiTier.Enhanced7B, LocalAiTier.Light3B]
                : [LocalAiTier.Enhanced7B],
            LocalAiTier.Light3B => [LocalAiTier.Light3B],
            _ => []
        };

        foreach (var tier in searchOrder)
        {
            if (!TierTagCandidates.TryGetValue(tier, out var candidates)) continue;
            foreach (string tag in candidates)
            {
                if (installedTags.Contains(tag))
                    return (tier, tag);
            }
        }
        return (LocalAiTier.ZeroModelT0, null);
    }

    public static LocalAiTier? InferTierFromTag(string? modelTag)
    {
        if (string.IsNullOrWhiteSpace(modelTag)) return null;
        foreach (var kv in TierTagCandidates)
        {
            if (kv.Value.Contains(modelTag, StringComparer.Ordinal))
                return kv.Key;
        }
        string lower = modelTag.ToLowerInvariant();
        if (lower.Contains("7b", StringComparison.Ordinal)) return LocalAiTier.Enhanced7B;
        if (lower.Contains("3b", StringComparison.Ordinal)) return LocalAiTier.Light3B;
        return null;
    }
}
