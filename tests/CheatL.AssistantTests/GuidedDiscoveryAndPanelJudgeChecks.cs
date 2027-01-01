// SPDX-License-Identifier: GPL-3.0-or-later
using System.Net;
using System.Text;
using System.Text.Json;
using CheatL.Assistant;

namespace CheatL.AssistantTests;

internal static class GuidedDiscoveryAndPanelJudgeChecks
{
    sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return fn(request);
        }
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        string prevModel = LocalTrainerTranslator.ActiveModel;
        LocalTrainerTranslator.ActiveModel = "cheatl-field-7b:latest";
        try
        {
            // 1. LocalGuidedDiscoveryAdvisor: grounded filtering rejects hallucinated symbols
            {
                var input = new GuidedDiscoveryInput(
                    "unity_mono",
                    "WRAPPERS: OpaqueBox{Int32 val}\nCLASSES:\n[S] WalletManager : MonoBehaviour { OpaqueBox coinPool, Int32 startMoney }\n",
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "WalletManager", "BattleHero" },
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "coinPool", "hp" },
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "OpaqueBox" });

                var handler = new StubHandler(_ =>
                {
                    string payload = JsonSerializer.Serialize(new
                    {
                        model = "cheatl-field-7b:latest",
                        done = true,
                        message = new
                        {
                            content = """{"priority_classes":["WalletManager","HallucinatedBoss"],"priority_fields":["coinPool","fakeField"],"wrapper_classes":["OpaqueBox{Int32 val}","FakeWrapper"],"rationale":"优先扫描钱包和自定义数值盒"}"""
                        }
                    });
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(payload, Encoding.UTF8, "application/json")
                    });
                });

                using var advisor = new LocalGuidedDiscoveryAdvisor(new Uri("http://127.0.0.1:11435/"), handler);
                var plan = await advisor.AdviseAsync(input);
                check(plan != null
                    && plan.FromLocalModel
                    && plan.PriorityClasses.SequenceEqual(["WalletManager"])
                    && plan.PriorityFields.SequenceEqual(["coinPool"])
                    && plan.CustomWrapperClasses.SequenceEqual(["OpaqueBox"])
                    && plan.Rationale.Contains("钱包", StringComparison.Ordinal),
                    "v292-guided-advisor-grounded: accepts valid schema symbols and strips hallucinated classes/fields/wrappers");

                // Fail closed on HTTP 500
                var failHandler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
                using var failAdvisor = new LocalGuidedDiscoveryAdvisor(new Uri("http://127.0.0.1:11435/"), failHandler);
                var failedPlan = await failAdvisor.AdviseAsync(input);
                check(failedPlan == null, "v292-guided-advisor-fail-closed: HTTP 500 returns null safely");
            }

            // 2. LocalPanelJudgeAdvisor: parses live_core / initial_config / inactive_zero / shadow_or_ui, rejects out-of-range, dedupes signatures, Clear() resets
            {
                var candidates = new PanelJudgeCandidate[]
                {
                    new(1, "MoneyManager.money", "MoneyManager", "money", "Int32", "5", "推测：金钱"),
                    new(2, "MoneyManager.startMoney", "MoneyManager", "startMoney", "Int32", "3", "startMoney · 待译"),
                    new(3, "BattleUnit.maxHealth", "BattleUnit", "maxHealth", "Int32", "0", "推测：最大生命"),
                    new(4, "HudView.shownHp", "HudView", "shownHp", "Int32", "50", "shownHp · 待译")
                };

                var handler = new StubHandler(_ =>
                {
                    string payload = JsonSerializer.Serialize(new
                    {
                        model = "cheatl-field-7b:latest",
                        done = true,
                        message = new
                        {
                            content = """{"verdicts":[{"index":1,"verdict":"live_core","zh_label":"当前金钱","reason":"实时正值货币"},{"index":2,"verdict":"initial_config","zh_label":"初始金钱","reason":"开局配置常量"},{"index":3,"verdict":"inactive_zero","reason":"非战斗休眠零值"},{"index":4,"verdict":"shadow_or_ui","reason":"界面显示影子"},{"index":99,"verdict":"live_core","reason":"越界应丢弃"}]}"""
                        }
                    });
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(payload, Encoding.UTF8, "application/json")
                    });
                });

                using var judge = new LocalPanelJudgeAdvisor(new Uri("http://127.0.0.1:11435/"), handler);
                bool firstRun = await judge.JudgePendingAsync("unity_mono", "strategy", candidates);
                bool secondDedup = await judge.JudgePendingAsync("unity_mono", "strategy", candidates);
                var res = judge.CachedResult;

                check(firstRun && !secondDedup && handler.Calls == 1 && res != null && res.VerdictsByFieldKey.Count == 4,
                    "v292-panel-judge-parse-dedup: parses 4 valid verdicts, drops out-of-range index 99, deduplicates identical signature");

                check(res!.VerdictsByFieldKey["MoneyManager.money"].Verdict == PanelJudgeVerdict.LiveCore
                    && res.VerdictsByFieldKey["MoneyManager.startMoney"].Verdict == PanelJudgeVerdict.InitialConfig
                    && res.VerdictsByFieldKey["MoneyManager.startMoney"].SuggestedZhLabel == "初始金钱"
                    && res.VerdictsByFieldKey["BattleUnit.maxHealth"].Verdict == PanelJudgeVerdict.InactiveZero
                    && res.VerdictsByFieldKey["HudView.shownHp"].Verdict == PanelJudgeVerdict.ShadowOrUi
                    && LocalPanelJudgeAdvisor.ScoreDeltaForVerdict(PanelJudgeVerdict.LiveCore) == 10
                    && LocalPanelJudgeAdvisor.ScoreDeltaForVerdict(PanelJudgeVerdict.LivePrimary) == 6
                    && LocalPanelJudgeAdvisor.ScoreDeltaForVerdict(PanelJudgeVerdict.InitialConfig) < 0
                    && LocalPanelJudgeAdvisor.ScoreDeltaForVerdict(PanelJudgeVerdict.InactiveZero) < 0
                    && LocalPanelJudgeAdvisor.ScoreDeltaForVerdict(PanelJudgeVerdict.ShadowOrUi) < 0,
                    "v296-panel-judge-verdicts: assigns accurate verdicts and keeps live_core boost gentle (+10) so core vitals/currencies stay rank-stable");

                judge.Clear();
                check(judge.CachedResult == null, "v292-panel-judge-clear: Clear() wipes cached verdicts for T0 switch");
            }
        }
        finally
        {
            LocalTrainerTranslator.ActiveModel = prevModel;
        }
    }
}
