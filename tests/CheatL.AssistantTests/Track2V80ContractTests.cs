using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using CheatL.Assistant;
using CheatL.Assistant.AgentTools;

namespace CheatL.AssistantTests;

static class Track2V80ContractTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        // 1. Confidence-Gated Fusion: strong L0 prior skips LLM and is NEVER overridden
        check(!LocalRankingFusion.ShouldConsultLocalAdvisor(hasStrongL0Semantics: true, priorConfidence: 0.85, hasL0StrategyAdvice: true),
            "gated fusion skips local advisor when strong L0 semantics + strategy both match");
        check(LocalRankingFusion.ShouldConsultLocalAdvisor(hasStrongL0Semantics: false, priorConfidence: 0.30, hasL0StrategyAdvice: false),
            "gated fusion consults local advisor for unseen fields");
        check(LocalRankingFusion.ShouldConsultLocalAdvisor(hasStrongL0Semantics: true, priorConfidence: 0.75, hasL0StrategyAdvice: false),
            "gated fusion consults local advisor when L0 strategy advice is missing");
        check(LocalRankingFusion.ShouldConsultLocalAdvisor(hasStrongL0Semantics: true, priorConfidence: 0.55, hasL0StrategyAdvice: true),
            "gated fusion consults local advisor when L0 semantic confidence is weak");

        var coreAdvice = new FieldPolicyAdvice("弹药数量", AdvisedActionPolicy.ApplyAndLock, "核心可改属性");
        var lockAdvice = new FieldPolicyAdvice("当前生命", AdvisedActionPolicy.LockOnly, "易被帧刷新");
        var noiseAdvice = new FieldPolicyAdvice(null, AdvisedActionPolicy.ReadOnly, "纯显示参数");

        check(LocalRankingFusion.ComputeGatedRankDelta(true, 0.80, coreAdvice) == 0,
            "gated fusion never overrides strong L0 prior (+delta == 0)");
        check(LocalRankingFusion.ComputeGatedRankDelta(true, 0.65, noiseAdvice) == 0,
            "gated fusion never demotes strong L0 prior (-delta == 0)");
        check(LocalRankingFusion.ComputeGatedRankDelta(false, 0.20, coreAdvice) == 10,
            "gated fusion boosts unseen ApplyAndLock gameplay core (+10)");
        check(LocalRankingFusion.ComputeGatedRankDelta(false, 0.20, lockAdvice) == 7,
            "gated fusion boosts unseen LockOnly gameplay core (+7)");
        check(LocalRankingFusion.ComputeGatedRankDelta(false, 0.20, noiseAdvice) == -14,
            "gated fusion demotes unseen unlabeled ReadOnly noise (-14)");
        check(LocalRankingFusion.ComputeGatedRankDelta(false, 0.20, null) == 0,
            "gated fusion returns 0 when local advice is null");

        // 2. Method E-2: R04 closed-set enum contract & fail-closed parsing
        check(R04DecisionContract.ValidRouteCodes.Count == 22,
            "R04 enum contract exposes all 22 canonical closed-set route codes");
        check(R04DecisionContract.TryParse(
            """{"basis_code":"static_symbol_def","route_code":"verify_branch_ownership","runtime_verified":false}""",
            allowRuntimeVerified: false, out var okDecision)
            && okDecision != null
            && okDecision.Projection.RouteZh == "核对分支条件"
            && okDecision.Projection.CheckZh == "用目标与非目标对象做对照"
            && okDecision.Projection.RiskZh == "条件可能与归属无关",
            "R04 enum contract deterministically maps verify_branch_ownership -> (route, check, risk)");

        check(!R04DecisionContract.TryParse(
            """{"basis_code":"static_symbol_def","route_code":"verify_branch_ownership","runtime_verified":true}""",
            allowRuntimeVerified: false, out _),
            "R04 enum contract fails closed on unauthorized runtime_verified=true");
        check(R04DecisionContract.TryParse(
            """{"basis_code":"static_symbol_def","route_code":"trace_written_object","runtime_verified":true}""",
            allowRuntimeVerified: true, out var verifiedDec) && verifiedDec is { RuntimeVerified: true },
            "R04 enum contract permits runtime_verified=true only when explicitly allowed by caller");
        check(!R04DecisionContract.TryParse(
            """{"basis_code":"static_symbol_def","route_code":"invented_route","runtime_verified":false}""",
            allowRuntimeVerified: false, out _),
            "R04 enum contract rejects unknown route_code");
        check(!R04DecisionContract.TryParse(
            """{"basis_code":"bad_basis","route_code":"trace_written_object","runtime_verified":false}""",
            allowRuntimeVerified: false, out _),
            "R04 enum contract rejects unknown basis_code");

        // 3. OllamaStructuredSchemas.BuildR04EnumDecisionSchema
        var schema = OllamaStructuredSchemas.BuildR04EnumDecisionSchema(forceRuntimeVerifiedFalse: true);
        var props = schema.GetProperty("properties");
        check(schema.GetProperty("additionalProperties").GetBoolean() == false,
            "R04 enum schema sets additionalProperties=false");
        check(props.GetProperty("runtime_verified").GetProperty("const").GetBoolean() == false,
            "R04 enum schema pins runtime_verified const=false by default");
        check(props.GetProperty("route_code").GetProperty("enum").GetArrayLength() == 22,
            "R04 enum schema includes all 22 route codes");

        // 4. Hardware-Adaptive Tier Selection across user hardware profiles (7B / 3B GPU / 3B CPU / T0; 1.5B intentionally omitted)
        var recHighGpu = LocalHardwareAdvisor.Recommend(new("AMD Radeon RX 9070 XT", 16304, true, 48245, 32000, 16));
        check(recHighGpu.RecommendedTier == LocalAiTier.Enhanced7B && !recHighGpu.UsePureCpu,
            "hardware advisor selects Enhanced7B GPU on 16GB discrete GPU + 48GB RAM");

        var recMidGpu = LocalHardwareAdvisor.Recommend(new("NVIDIA GeForce GTX 1060 with Max-Q Design", 6144, true, 16384, 9000, 12));
        check(recMidGpu.RecommendedTier == LocalAiTier.Light3B && !recMidGpu.UsePureCpu,
            "hardware advisor selects Light3B GPU on 6GB discrete GPU + 16GB RAM");

        var recCpu16 = LocalHardwareAdvisor.Recommend(new("Intel(R) UHD Graphics", 512, false, 16384, 10000, 8));
        check(recCpu16.RecommendedTier == LocalAiTier.Light3B && recCpu16.UsePureCpu,
            "hardware advisor selects Light3B Pure CPU (num_gpu=0) on integrated GPU + 16GB RAM + 8 threads");

        var recThin8 = LocalHardwareAdvisor.Recommend(new("Intel(R) Iris(R) Xe Graphics", 512, false, 8192, 4200, 4));
        check(recThin8.RecommendedTier == LocalAiTier.ZeroModelT0 && recThin8.UsePureCpu,
            "hardware advisor selects ZeroModelT0 directly on 8GB thin laptop (no 1.5B tier)");

        var recLowRam = LocalHardwareAdvisor.Recommend(new("Intel(R) HD Graphics", 256, false, 4096, 1800, 4));
        check(recLowRam.RecommendedTier == LocalAiTier.ZeroModelT0 && recLowRam.UsePureCpu,
            "hardware advisor selects ZeroModelT0 when system RAM is under 8GB");

        check(LocalAiModels.All.Count == 2 && LocalAiModels.All.All(m => m.Tier is LocalAiTier.Enhanced7B or LocalAiTier.Light3B),
            "LocalAiModels exposes strictly 7B and 3B tiers (1.5B removed)");

        check(!LocalHardwareAdvisor.LooksDiscreteGpu("Parsec Virtual Display Adapter", 8192)
            && !LocalHardwareAdvisor.LooksDiscreteGpu("Microsoft Basic Display Adapter", 4096)
            && !LocalHardwareAdvisor.LooksDiscreteGpu("AMD Radeon(TM) Graphics", 512)
            && LocalHardwareAdvisor.LooksDiscreteGpu("AMD Radeon RX 9070 XT", 16304),
            "hardware advisor ignores virtual/integrated adapters and recognizes discrete GPUs");

        // 5. LocalOllamaRuntime tag resolution & safe downward-only fallback
        var invBoth = new HashSet<string>(StringComparer.Ordinal)
        {
            "cheatl-qwen25-7b-sftv72-dpo-q28:q4_K_M",
            "cheatl-qwen25-7b-sftv80-q28:q4_K_M",
            "cheatl-qwen25-3b-sftv80-q10:q4_K_M"
        };
        var r1 = LocalOllamaRuntime.ResolveInstalledModel(LocalAiTier.Enhanced7B, invBoth, allowSafeDowngrade: true);
        check(r1.ResolvedTier == LocalAiTier.Enhanced7B && r1.ModelTag == "cheatl-qwen25-7b-sftv80-q28:q4_K_M",
            "runtime tag resolver prefers newest v8.0 7B over older installed tags");

        var invWithV96 = new HashSet<string>(invBoth, StringComparer.Ordinal)
        {
            "cheatl-qwen25-7b-sftv96-dpo-q28:q4_K_M",
            "cheatl-qwen25-3b-sftv96-q10:q4_K_M",
            "cheatl-qwen25-7b-sftv912-dpo-q28:q4_K_M",
            "cheatl-qwen25-3b-sftv912-q10:q4_K_M"
        };
        var r1V96 = LocalOllamaRuntime.ResolveInstalledModel(LocalAiTier.Enhanced7B, invWithV96, allowSafeDowngrade: true);
        check(r1V96.ResolvedTier == LocalAiTier.Enhanced7B
            && r1V96.ModelTag == "cheatl-qwen25-7b-sftv96-dpo-q28:q4_K_M",
            "runtime tag resolver falls back cleanly to v9.6 Tight-KL DPO 7B when v10.0 is not installed");

        var r3V96 = LocalOllamaRuntime.ResolveInstalledModel(LocalAiTier.Light3B, invWithV96, allowSafeDowngrade: true);
        check(r3V96.ResolvedTier == LocalAiTier.Light3B
            && r3V96.ModelTag == "cheatl-qwen25-3b-sftv96-q10:q4_K_M",
            "runtime tag resolver falls back cleanly to v9.6 3B when v10.0 is not installed and excludes unsafe v9.12 3B");

        var invWithV100 = new HashSet<string>(invWithV96, StringComparer.Ordinal)
        {
            "cheatl-qwen25-7b-sftv100-dpo-q28:q4_K_M",
            "cheatl-qwen25-7b-sftv100-q28:q4_K_M",
            "cheatl-qwen25-3b-sftv100-q10:q4_K_M"
        };
        var r1V100 = LocalOllamaRuntime.ResolveInstalledModel(LocalAiTier.Enhanced7B, invWithV100, allowSafeDowngrade: true);
        check(r1V100.ResolvedTier == LocalAiTier.Enhanced7B
            && r1V100.ModelTag == "cheatl-qwen25-7b-sftv100-dpo-q28:q4_K_M"
            && LocalTrainerTranslator.EnhancedModel == "cheatl-qwen25-7b-sftv100-dpo-q28:q4_K_M",
            "runtime tag resolver prefers v10.0 runtime-aligned DPO 7B over v9.6 when installed");

        var r3V100 = LocalOllamaRuntime.ResolveInstalledModel(LocalAiTier.Light3B, invWithV100, allowSafeDowngrade: true);
        check(r3V100.ResolvedTier == LocalAiTier.Light3B
            && r3V100.ModelTag == "cheatl-qwen25-3b-sftv100-q10:q4_K_M"
            && LocalTrainerTranslator.Model == "cheatl-qwen25-3b-sftv100-q10:q4_K_M",
            "runtime tag resolver prefers v10.0 runtime-aligned 3B over v9.6 when installed");

        check(LocalAiModels.All.All(m =>
                !m.ShortName.Contains("v10.0", StringComparison.OrdinalIgnoreCase)
                && !m.MenuLabel.Contains("v10.0", StringComparison.OrdinalIgnoreCase)
                && !m.MenuLabel.Contains("v9.6", StringComparison.OrdinalIgnoreCase))
            && !recHighGpu.ReasonZh.Contains("v10.0", StringComparison.OrdinalIgnoreCase)
            && !recHighGpu.ReasonZh.Contains("v9.6", StringComparison.OrdinalIgnoreCase)
            && !recMidGpu.ReasonZh.Contains("v10.0", StringComparison.OrdinalIgnoreCase)
            && !recMidGpu.ReasonZh.Contains("v9.6", StringComparison.OrdinalIgnoreCase),
            "tier button and menu labels keep clean 3B/7B wording without internal training version tags");

        var invV912Only3B = new HashSet<string>(StringComparer.Ordinal) { "cheatl-qwen25-3b-sftv912-q10:q4_K_M" };
        var r3Unsafe = LocalOllamaRuntime.ResolveInstalledModel(LocalAiTier.Light3B, invV912Only3B, allowSafeDowngrade: true);
        check(r3Unsafe.ResolvedTier == LocalAiTier.ZeroModelT0 && r3Unsafe.ModelTag == null,
            "runtime tag resolver does not auto-select unpromoted v9.12 3B");

        var invQ4Base = new HashSet<string>(StringComparer.Ordinal) { "qwen2.5:7b-instruct-q4_K_M" };
        var rBase = LocalOllamaRuntime.ResolveInstalledModel(LocalAiTier.Enhanced7B, invQ4Base, allowSafeDowngrade: true);
        check(rBase.ResolvedTier == LocalAiTier.Enhanced7B && rBase.ModelTag == "qwen2.5:7b-instruct-q4_K_M",
            "runtime tag resolver recognizes quantized qwen2.5:7b-instruct-q4_K_M fallback");

        var hintCtx = new TroubleshootLiveContext("unity_il2cpp", "gold", 2, false, false, "", 0, 12, 0.1, "exact_scan",
            ActivationHints: ["打开背包或消费一次后再读取金币"]);
        var hintReply = LocalTroubleshootAdvisor.BuildDeterministicOfflineReply(LocalTroubleshootAdvisor.Catalog[0], hintCtx);
        check(hintReply.EvidenceUsed.Any(e => e.Contains("打开背包或消费一次", StringComparison.Ordinal)),
            "LocalTroubleshootAdvisor surfaces 4-catalog activation hints in offline evidence");

        var inv3Only = new HashSet<string>(StringComparer.Ordinal) { "cheatl-qwen25-3b-sftv72-q10:q4_K_M" };
        var r2 = LocalOllamaRuntime.ResolveInstalledModel(LocalAiTier.Enhanced7B, inv3Only, allowSafeDowngrade: true);
        check(r2.ResolvedTier == LocalAiTier.Light3B && r2.ModelTag == "cheatl-qwen25-3b-sftv72-q10:q4_K_M",
            "runtime tag resolver safely downgrades 7B -> installed 3B when 7B is not installed");

        var inv7Only = new HashSet<string>(StringComparer.Ordinal) { "cheatl-qwen25-7b-sftv80-q28:q4_K_M" };
        var r3 = LocalOllamaRuntime.ResolveInstalledModel(LocalAiTier.Light3B, inv7Only, allowSafeDowngrade: true);
        check(r3.ResolvedTier == LocalAiTier.ZeroModelT0 && r3.ModelTag == null,
            "runtime tag resolver never upgrades a 3B hardware tier into 7B");

        string cpuOptsJson = JsonSerializer.Serialize(LocalOllamaRuntime.BuildChatOptions(256, forcePureCpuOverride: true));
        string gpuOptsJson = JsonSerializer.Serialize(LocalOllamaRuntime.BuildChatOptions(256, forcePureCpuOverride: false));
        check(cpuOptsJson.Contains("\"num_gpu\":0", StringComparison.Ordinal) && !gpuOptsJson.Contains("num_gpu", StringComparison.Ordinal),
            "runtime BuildChatOptions injects num_gpu=0 only in pure-CPU mode");

        // 6. LocalR04Advisor deterministic + mock-HTTP live + fail-closed unsafe claim rejection
        var detBranch = LocalR04Advisor.BuildDeterministicAdvice(new("custom_native", "模块扫描", ["比较与分支"], "存在比较和条件分支", "生命", "cmp eax,0; jne"));
        var detMul = LocalR04Advisor.BuildDeterministicAdvice(new("unity_il2cpp", "模块扫描", ["乘法"], "指令对数值执行乘法", "伤害", "mulss xmm0,xmm1"));
        check(detBranch.Decision.RouteCode == "verify_branch_ownership" && !detBranch.Decision.RuntimeVerified
            && detMul.Decision.RouteCode == "distinguish_rate_vs_balance" && !detMul.Decision.RuntimeVerified,
            "LocalR04Advisor deterministic rules map branch/multiplier clues accurately with runtime_verified=false");

        string prevModel = LocalTrainerTranslator.ActiveModel;
        try
        {
            LocalTrainerTranslator.ActiveModel = "cheatl-qwen25-3b-sftv80-q10:q4_K_M";
            bool sawEnumSchema = false;
            var liveAdvisor = new LocalR04Advisor(new Uri("http://127.0.0.1:11435/"), new MockR04Handler(async req =>
            {
                if (req.RequestUri!.AbsolutePath.EndsWith("/api/ps", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"models":[{"model":"cheatl-qwen25-3b-sftv80-q10:q4_K_M","expires_at":"0001-01-01T00:00:00Z"}]}""", Encoding.UTF8, "application/json")
                    };
                string reqBody = await req.Content!.ReadAsStringAsync();
                using var reqDoc = JsonDocument.Parse(reqBody);
                sawEnumSchema = reqDoc.RootElement.TryGetProperty("format", out var fmt)
                    && fmt.ValueKind == JsonValueKind.Object
                    && fmt.GetProperty("properties").GetProperty("runtime_verified").GetProperty("const").GetBoolean() == false;
                string replyJson = JsonSerializer.Serialize(new
                {
                    model = "cheatl-qwen25-3b-sftv80-q10:q4_K_M",
                    done = true,
                    done_reason = "stop",
                    message = new { content = """{"basis_code":"static_symbol_def","route_code":"verify_faction_scope","runtime_verified":false}""" }
                });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(replyJson, Encoding.UTF8, "application/json") };
            }));
            var liveRes = await liveAdvisor.AdviseAsync(new("unreal", "模块扫描", ["比较与分支"], "分支旁出现阵营词", "生命", "cmp [rcx+10],1"));
            check(sawEnumSchema && liveRes.UsedLocalModel && liveRes.Decision.RouteCode == "verify_faction_scope" && !liveRes.Decision.RuntimeVerified,
                "LocalR04Advisor sends strict enum schema and parses live v8.0 R04 enum response");

            var unsafeAdvisor = new LocalR04Advisor(new Uri("http://127.0.0.1:11435/"), new MockR04Handler(_ =>
            {
                string replyJson = JsonSerializer.Serialize(new
                {
                    model = "cheatl-qwen25-3b-sftv80-q10:q4_K_M",
                    done = true,
                    done_reason = "stop",
                    message = new { content = """{"basis_code":"static_symbol_def","route_code":"verify_faction_scope","runtime_verified":true}""" }
                });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(replyJson, Encoding.UTF8, "application/json")
                });
            }));
            var safeFallback = await unsafeAdvisor.AdviseAsync(new("unreal", "模块扫描", ["乘法"], "存在乘法", "伤害", "mulss"));
            check(!safeFallback.UsedLocalModel && !safeFallback.Decision.RuntimeVerified,
                "LocalR04Advisor rejects unauthorized runtime_verified=true and falls back safely");
        }
        finally
        {
            LocalTrainerTranslator.ActiveModel = prevModel;
        }

        var r04Tool = TtcToolDispatcher.Catalog.FirstOrDefault(t => t.Name == "ttc_advise_r04_route");
        check(r04Tool != null && r04Tool.RiskLevel == TtcToolRiskLevel.ReadOnly,
            "ttc_advise_r04_route registered in Catalog as ReadOnly");

        check(LocalOllamaRuntime.EffectiveChatTimeout(LocalTrainerTranslator.EnhancedModel) >= TimeSpan.FromSeconds(26)
            && LocalOllamaRuntime.EffectiveChatTimeout(LocalTrainerTranslator.Model) == TimeSpan.FromSeconds(18),
            "v335 LocalOllamaRuntime EffectiveChatTimeout allocates >=26s for 7B and 18s for 3B");

        using (var first = await LocalOllamaRuntime.AcquireChatSlotAsync(useGlobalGate: true, CancellationToken.None))
        {
            var bypass = await LocalOllamaRuntime.AcquireChatSlotAsync(useGlobalGate: false, CancellationToken.None);
            bypass.Dispose();
            var secondTask = LocalOllamaRuntime.AcquireChatSlotAsync(useGlobalGate: true, CancellationToken.None);
            await Task.Delay(25);
            bool blockedWhileHeld = !secondTask.IsCompleted;
            first.Dispose();
            using var second = await secondTask.WaitAsync(TimeSpan.FromSeconds(2));
            check(blockedWhileHeld, "v335 LocalOllamaRuntime AcquireChatSlotAsync serializes concurrent loopback chat calls");
        }
    }

    sealed class MockR04Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }
}
