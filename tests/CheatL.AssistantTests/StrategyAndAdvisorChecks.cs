using System.Net;
using System.Text;
using System.Text.Json;
using CheatL.Assistant;

internal static class StrategyAndAdvisorChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var prior = new L0RankingSnapshot(
            strategies:
            [
                new("godot", "roguelite_combat", "regen", "set_zero_lock", "*", "currenthealth|health", "int", "lock_only", 2.5, 42, "高频回血区间易拉回，建议仅用锁定"),
                new("unity", "*", "wallet", "apply_and_lock", "player", "gold", "int", "apply", 2.0, 30, "金钱源头可先应用再按需锁定")
            ],
            catalogVersion: "v3.7");

        var matchHealth = L0StrategyAdvisor.Match(prior, "godot3", "roguelite_combat", "actor", "currenthealth", "current_stats.health", "Int64");
        check(matchHealth is { PolicyHint: AdvisedActionPolicy.LockOnly, PolicyLabel: "建议：仅锁定" },
            "L0StrategyAdvisor matches Godot lock_only strategy cleanly");

        var matchGold = L0StrategyAdvisor.Match(prior, "unity_mono", "rpg", "player", "gold", "gold", "Int32");
        check(matchGold is { PolicyHint: AdvisedActionPolicy.ApplyAndLock, PolicyLabel: "建议：应用 + 锁定" },
            "L0StrategyAdvisor matches parent unity family to apply_and_lock strategy");

        var observed = new L0RankingSnapshot(strategies:
            [new("*", "*", "lexical_pair", "lock_correlation", "*", "shield", "*", "observe_only", 12, 4, "静态共现")]);
        var advice = L0StrategyAdvisor.Match(observed, "unity", "general", "component", "shield", "shield", "single");
        check(advice is { PolicyHint: AdvisedActionPolicy.ReadOnly, SuggestedTargetHint: "" },
            "Static co-occurrence stays read-only even when a strategy name mentions lock");

        // Closed-enum LocalFieldAdvisor parsing & safety checks
        string validChat = JsonSerializer.Serialize(new
        {
            model = LocalTrainerTranslator.Model,
            done = true,
            done_reason = "stop",
            message = new
            {
                role = "assistant",
                content = """{"0":{"label":"当前护盾","policy":"lock_only","reason":"每帧按装备重算"},"1":{"label":"金币","policy":"apply_and_lock","reason":"持久货币源头"}}"""
            }
        });
        using var doc = JsonDocument.Parse(validChat);
        var parsed = LocalFieldAdvisor.ReadAdvices(doc.RootElement, 2);
        check(parsed[0] is { Label: "当前护盾", RecommendedPolicy: AdvisedActionPolicy.LockOnly, Reason: "每帧按装备重算" }
            && parsed[1] is { Label: "金币", RecommendedPolicy: AdvisedActionPolicy.ApplyAndLock },
            "LocalFieldAdvisor parses strict closed-enum policy JSON cleanly");

        var badMock = new FakeHandler();
        using var advisor = new LocalFieldAdvisor(handler: badMock);
        bool ran = await advisor.AdvisePendingAsync([new("godot", "player", "shield", "Int32")]);
        check(ran && advisor.CachedAdviceFor(new("godot", "player", "shield", "Int32")) is { RecommendedPolicy: AdvisedActionPolicy.LockOnly },
            "LocalFieldAdvisor transport caches policy advice cleanly on loopback");
    }

    sealed class FakeHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath == "/api/ps")
            {
                string ps = JsonSerializer.Serialize(new
                {
                    models = new[] { new { model = LocalTrainerTranslator.Model, expires_at = DateTimeOffset.UtcNow.AddMinutes(5) } }
                });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ps, Encoding.UTF8, "application/json") });
            }
            string chat = JsonSerializer.Serialize(new
            {
                model = LocalTrainerTranslator.Model,
                done = true,
                done_reason = "stop",
                message = new
                {
                    role = "assistant",
                    content = """{"0":{"label":"当前护盾","policy":"lock_only","reason":"易重算"}}"""
                }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(chat, Encoding.UTF8, "application/json") });
        }
    }
}
