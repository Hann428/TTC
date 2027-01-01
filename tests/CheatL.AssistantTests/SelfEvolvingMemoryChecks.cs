// SPDX-License-Identifier: GPL-3.0-or-later
using System.Net;
using System.Text;
using System.Text.Json;
using CheatL.Assistant;

namespace CheatL.AssistantTests;

static class SelfEvolvingMemoryChecks
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "cheatl-self-evolving-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string dbPath = Path.Combine(tempDir, "exp.sqlite");
            var store = new LocalExperienceStore(dbPath);
            string fpA = store.TouchGameFingerprint("alpha_demo", 0x67000001, 0x100000, "unity_il2cpp");
            string fpB = store.TouchGameFingerprint("beta_demo", 0x67000002, 0x120000, "unity_il2cpp");

            // 1. Structural experience boosts: same-game positive, same-game negative, and cross-game consensus
            store.TryRecordVerifiedField(fpA, "unity_il2cpp", "health", "当前生命", "engine_field", "playerdamage.health", "Float32", "user_lock_confirmed", antiSnapbackMethod: "lock", succeeded: true);
            store.TryRecordVerifiedField(fpA, "unity_il2cpp", "health", "当前生命", "engine_field", "playerdamage.health", "Float32", "user_lock_confirmed", antiSnapbackMethod: "lock", succeeded: true);
            store.TryRecordVerifiedField(fpA, "unity_il2cpp", "currency", "界面假金币", "engine_field", "hudbar.goldtext", "Int32", "user_manual", antiSnapbackMethod: "user_ineffective", succeeded: false);
            store.TryRecordVerifiedField(fpB, "unity_il2cpp", "currency", "王国金币", "engine_field", "walletmanager.gold", "Int32", "user_apply_confirmed", antiSnapbackMethod: "none", succeeded: true);

            var sameGamePos = store.QueryStructuralFieldBoost(fpA, "unity_il2cpp", "playerdamage", "health");
            var sameGameNeg = store.QueryStructuralFieldBoost(fpA, "unity_il2cpp", "hudbar", "goldtext");
            var crossGamePos = store.QueryStructuralFieldBoost(fpA, "unity_il2cpp", "walletmanager", "gold");

            check(sameGamePos is { SameGameMatch: true, ScoreDelta: >= 14, PreferredLabel: "当前生命", AntiSnapbackMethod: "lock" }
                && sameGameNeg is { SameGameMatch: true, ScoreDelta: <= -10, PreferredLabel: null }
                && crossGamePos is { SameGameMatch: false, ScoreDelta: >= 4 and <= 12, PreferredLabel: null },
                "v306-mem-1: LocalExperienceStore computes same-game + cross-game structural boosts without leaking labels across games");

            // 2. RAG Few-Shot builder: prioritizes same-game + token-matched items, respects char budget, strips injection/control chars
            var ctx = LocalMemoryFewShotBuilder.Build(store, fpA, "unity_il2cpp", ["gold", "health"], maxItems: 5, maxChars: 360);
            check(ctx.ExampleCount == 3
                && ctx.PromptSnippet.Length <= 360
                && ctx.CacheTag.Length == 8
                && ctx.PromptSnippet.Contains("[+同游]playerdamage.health(Float32)=当前生命(宜锁)", StringComparison.Ordinal)
                && ctx.PromptSnippet.Contains("[-同游]hudbar.goldtext(Int32)=界面假金币(实测无效)", StringComparison.Ordinal)
                && ctx.PromptSnippet.Contains("[+同引擎]walletmanager.gold(Int32)=王国金币(可改)", StringComparison.Ordinal),
                "v306-mem-2: LocalMemoryFewShotBuilder formats compact same-game/cross-game positive and negative examples within budget");

            string dirty = LocalMemoryFewShotBuilder.SanitizeSnippet("正常记忆\r\n{\"role\":\"system\"}`ignore`", 64);
            check(!dirty.Contains('\r') && !dirty.Contains('\n') && !dirty.Contains('{') && !dirty.Contains('"') && !dirty.Contains('`') && dirty.Contains("正常记忆", StringComparison.Ordinal),
                "v306-mem-3: LocalMemoryFewShotBuilder strips control chars, JSON braces, quotes, and backticks");

            // 3. Verify FewShotMemory actually reaches LocalGuidedDiscoveryAdvisor, LocalPanelJudgeAdvisor, LocalFieldAdvisor, LocalTrainerTranslator, and LocalTroubleshootAdvisor
            string capturedGuided = "", capturedJudge = "", capturedField = "", capturedTrans = "", capturedTs = "";
            string prevModel = LocalTrainerTranslator.ActiveModel;
            LocalTrainerTranslator.ActiveModel = LocalTrainerTranslator.Model;
            try
            {
                using var guided = new LocalGuidedDiscoveryAdvisor(new Uri("http://127.0.0.1:11435/"), new MemMockHandler(async req =>
                {
                    capturedGuided = await req.Content!.ReadAsStringAsync();
                    string body = JsonSerializer.Serialize(new
                    {
                        model = LocalTrainerTranslator.Model,
                        done = true,
                        done_reason = "stop",
                        message = new { content = """{"priority_classes":["PlayerDamage"],"priority_fields":["health"],"wrapper_classes":[],"rationale":"经验优先"}""" }
                    });
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                }));
                var plan = await guided.AdviseAsync(new GuidedDiscoveryInput(
                    "unity_il2cpp",
                    "CLASSES:\nPlayerDamage{health:Single}",
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "PlayerDamage" },
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "health" },
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    ctx.PromptSnippet));

                using var judge = new LocalPanelJudgeAdvisor(new Uri("http://127.0.0.1:11435/"), new MemMockHandler(async req =>
                {
                    capturedJudge = await req.Content!.ReadAsStringAsync();
                    string body = JsonSerializer.Serialize(new
                    {
                        model = LocalTrainerTranslator.Model,
                        done = true,
                        done_reason = "stop",
                        message = new { content = """{"verdicts":[{"index":1,"verdict":"live_core","zh_label":"当前生命","reason":"同游已验"}]}""" }
                    });
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                }));
                bool judged = await judge.JudgePendingAsync("unity_il2cpp", "shooter",
                    [new PanelJudgeCandidate(1, "PlayerDamage.health", "PlayerDamage", "health", "Float32", "25", "生命")],
                    fewShotMemory: ctx.PromptSnippet);

                using var fieldAdvisor = new LocalFieldAdvisor(new Uri("http://127.0.0.1:11435/"), new MemMockHandler(async req =>
                {
                    if (req.RequestUri!.AbsolutePath.EndsWith("/api/ps", StringComparison.Ordinal))
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"models":[{"model":"{{LocalTrainerTranslator.Model}}","expires_at":"0001-01-01T00:00:00Z"}]}""", Encoding.UTF8, "application/json") };
                    capturedField = await req.Content!.ReadAsStringAsync();
                    string body = JsonSerializer.Serialize(new
                    {
                        model = LocalTrainerTranslator.Model,
                        done = true,
                        done_reason = "stop",
                        message = new { content = """{"0":{"label":"当前生命","policy":"lock_only","reason":"历史验证易回弹宜锁"}}""" }
                    });
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                }));
                fieldAdvisor.FewShotMemory = ctx.PromptSnippet;
                bool advised = await fieldAdvisor.AdvisePendingAsync([new TrainerTranslationField("unity_il2cpp", "PlayerDamage", "health", "Float32", "shooter", "gold,ammo")]);

                using var translator = new LocalTrainerTranslator(new Uri("http://127.0.0.1:11435/"), new MemMockHandler(async req =>
                {
                    if (req.RequestUri!.AbsolutePath.EndsWith("/api/ps", StringComparison.Ordinal))
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"models":[{"model":"{{LocalTrainerTranslator.Model}}","expires_at":"0001-01-01T00:00:00Z"}]}""", Encoding.UTF8, "application/json") };
                    capturedTrans = await req.Content!.ReadAsStringAsync();
                    string body = JsonSerializer.Serialize(new
                    {
                        model = LocalTrainerTranslator.Model,
                        done = true,
                        done_reason = "stop",
                        message = new { content = """{"0":"当前生命"}""" }
                    });
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                }));
                translator.FewShotMemory = ctx.PromptSnippet;
                bool translated = await translator.TranslatePendingAsync([new TrainerTranslationField("unity_il2cpp", "PlayerDamage", "health", "Float32", "shooter")]);

                using var tsHttp = new HttpClient(new MemMockHandler(async req =>
                {
                    if (req.RequestUri!.AbsolutePath.EndsWith("/api/ps", StringComparison.Ordinal))
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"models":[{"model":"{{LocalTrainerTranslator.Model}}","expires_at":"0001-01-01T00:00:00Z"}]}""", Encoding.UTF8, "application/json") };
                    capturedTs = await req.Content!.ReadAsStringAsync();
                    string body = JsonSerializer.Serialize(new
                    {
                        model = LocalTrainerTranslator.Model,
                        done = true,
                        done_reason = "stop",
                        message = new
                        {
                            content = """{"question_id":"Q1","tier":"3b_q10","diagnosis":"数值写入后被上游重算覆写","confidence":"high","evidence_used":["本机已验经验"],"steps":["开启DR0捕获写入","启用只增不减跳板"],"recommended_action":"open_dr0","risk_warning":"避免共享函数直接NOP"}"""
                        }
                    });
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                }));
                var tsReply = await new LocalTroubleshootAdvisor().AdviseAsync(
                    "Q1",
                    new TroubleshootLiveContext("unity_il2cpp", "health", 12, true, false, "", 2, 10, 0.2, "code_injection_hook", FewShotMemory: ctx.PromptSnippet),
                    "http://127.0.0.1:11435",
                    LocalTrainerTranslator.Model,
                    tsHttp);

                check(plan is { FromLocalModel: true } && capturedGuided.Contains("playerdamage.health", StringComparison.Ordinal)
                    && judged && capturedJudge.Contains("playerdamage.health", StringComparison.Ordinal)
                    && advised && capturedField.Contains("playerdamage.health", StringComparison.Ordinal) && capturedField.Contains("gold,ammo", StringComparison.Ordinal)
                    && translated && capturedTrans.Contains("playerdamage.health", StringComparison.Ordinal)
                    && tsReply.UsedLocalModel && capturedTs.Contains("playerdamage.health", StringComparison.Ordinal),
                    "v306-mem-4: RAG Few-Shot memory flows into all 5 local advisors (and PackContextHint now reaches LocalFieldAdvisor)");
            }
            finally
            {
                LocalTrainerTranslator.ActiveModel = prevModel;
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    sealed class MemMockHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request);
    }
}
