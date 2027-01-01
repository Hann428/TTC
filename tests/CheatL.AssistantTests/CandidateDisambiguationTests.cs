using System.Net;
using System.Text;
using System.Text.Json;
using CheatL.Assistant;

internal static class CandidateDisambiguationTests
{
    const string FirstLine = "C1 在动作前后从 125.75 到 110.50。";
    const string SecondLine = "C2 前后保持 300.00。";
    const string StaticClue = "先验线索：余额相关符号经常出现。";
    const string Goal = "核对变化，但保留未经过验证的归属。";
    static readonly AiConnection Local = new("http://127.0.0.1:11434/v1", "local-advisory-test", "", streaming: true);

    internal static async Task Run(Action<bool, string> check)
    {
        var source = new List<string> { FirstLine };
        var draft = AiDraft.CreateDisambiguation(Goal, [new("C1", "当前观察", source), new("C2", "对照观察", [SecondLine])], [StaticClue]);
        source[0] = "创建后修改的伪造观察";
        var wire = new FakeTransport(Reply("C1", [FirstLine]), request =>
        {
            check(request.RequestUri?.AbsoluteUri == "http://127.0.0.1:11434/v1/chat/completions",
                "disambiguation uses exactly the selected loopback chat endpoint");
            using var call = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var body = call.RootElement;
            var schema = body.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema");
            var choices = schema.GetProperty("properties").GetProperty("decision").GetProperty("enum");
            check(choices.EnumerateArray().Select(value => value.GetString()).SequenceEqual(new[] { "A0", "C1", "C2" })
                && !schema.GetProperty("additionalProperties").GetBoolean()
                && schema.GetProperty("required").GetArrayLength() == 4
                && !body.TryGetProperty("tools", out _)
                && (!body.TryGetProperty("stream", out var stream) || !stream.GetBoolean()),
                "disambiguation sends a separate four-field schema and no streamed text or tools");
            var messages = body.GetProperty("messages");
            check(messages.GetArrayLength() == 2 && messages[1].GetProperty("content").GetString() == draft.User,
                "disambiguation sends the exact preview once without hidden conversation data");
            using var context = JsonDocument.Parse(draft.User);
            check(context.RootElement.GetProperty("candidates")[0].GetProperty("observations")[0].GetString() == FirstLine
                && context.RootElement.GetProperty("l0_prior").GetProperty("clues")[0].GetString() == StaticClue,
                "mutable observations are snapshotted and static hints are separate");
        });
        int updates = 0;
        var answer = await AssistantClient.SendAsync(Local, draft, _ => updates++, default, wire);
        check(answer.Text.StartsWith("建议优先核对 C1", StringComparison.Ordinal)
            && answer.Text.Contains(FirstLine, StringComparison.Ordinal) && !answer.Text.Contains(StaticClue, StringComparison.Ordinal)
            && !answer.Limited && updates == 0 && wire.Calls == 1,
            "validated selection renders the original observation and never raw provider data");

        var allCandidates = Enumerable.Range(1, 5)
            .Select(n => new CandidateDisambiguationCandidate($"C{n}", $"观察 {n}", [$"C{n} 前读 10，后读 20。"])).ToArray();
        var allDraft = AiDraft.CreateDisambiguation(Goal, allCandidates);
        foreach (var candidate in allCandidates)
        {
            var selection = new FakeTransport(Reply(candidate.Id, candidate.Observations));
            answer = await AssistantClient.SendAsync(Local, allDraft, null, default, selection);
            check(answer.Text.StartsWith("建议优先核对 " + candidate.Id, StringComparison.Ordinal) && selection.Calls == 1,
                "displayed candidate " + candidate.Id + " is accepted with its own observation");
        }

        foreach (var (code, text) in new[]
        {
            ("all_derived_values", "派生值"), ("target_owner_missing", "属于目标对象"),
            ("indistinguishable_candidates", "多项候选"), ("event_window_mismatch", "时间窗口"),
            ("conflicting_observations", "互相矛盾"), ("incomplete_observation", "不完整"),
            ("effect_not_observed", "尚未观察"), ("binding_changed", "绑定已经变化")
        })
        {
            var abstain = new FakeTransport(Reply("A0", [FirstLine, SecondLine], code));
            answer = await AssistantClient.SendAsync(Local, draft, null, default, abstain);
            check(answer.Text.StartsWith("建议暂不选定（A0）", StringComparison.Ordinal) && answer.Text.Contains(text, StringComparison.Ordinal)
                && !answer.Text.Contains(code, StringComparison.Ordinal) && abstain.Calls == 1,
                "abstention reason is localized deterministically: " + code);
        }

        foreach (var (name, reply, code) in new[]
        {
            ("invented quotation", Reply("C1", ["模型捏造的观察。"]), "EVIDENCE"),
            ("numeric truncation", Reply("C1", ["C1 在动作前后从 125.75 到 110.5"]), "EVIDENCE"),
            ("substring of candidate identifier", Reply("C1", ["C1"]), "EVIDENCE"),
            ("full quote from nondisplayed identifier", Reply("C1", ["C10 在动作前后从 125.75 到 110.50。"]), "EVIDENCE"),
            ("only another candidate's observation", Reply("C1", [SecondLine]), "EVIDENCE"),
            ("only prior clue", Reply("C1", [StaticClue]), "EVIDENCE"),
            ("only task instruction", Reply("C1", [Goal]), "EVIDENCE"),
            ("modified original list after snapshot", Reply("C1", [source[0]]), "EVIDENCE"),
            ("empty evidence list", Reply("C1", []), "EVIDENCE"),
            ("empty evidence string", Reply("C1", [""]), "EVIDENCE"),
            ("duplicate evidence", Reply("C1", [FirstLine, FirstLine]), "EVIDENCE"),
            ("non-string evidence", """{"decision":"C1","abstain":false,"evidence_basis":[125.75],"abstain_reason":null}""", "EVIDENCE"),
            ("nondisplayed C5", Reply("C5", [FirstLine]), "FORMAT"),
            ("C10 outside declared IDs", Reply("C10", [FirstLine]), "FORMAT"),
            ("lowercase candidate ID", Reply("c1", [FirstLine]), "FORMAT"),
            ("unknown abstain reason", Reply("A0", [FirstLine], "guess"), "FORMAT"),
            ("selected with abstain code", Reply("C1", [FirstLine], "binding_changed"), "FORMAT"),
            ("abstain without code", Reply("A0", [FirstLine]), "FORMAT"),
            ("decision and bool disagree", """{"decision":"C1","abstain":true,"evidence_basis":[],"abstain_reason":null}""", "FORMAT"),
            ("abstain supplied as string", """{"decision":"C1","abstain":"false","evidence_basis":[],"abstain_reason":null}""", "FORMAT"),
            ("extra field", """{"decision":"C1","abstain":false,"evidence_basis":[],"abstain_reason":null,"command":"apply"}""", "FORMAT"),
            ("duplicate field", """{"decision":"C1","abstain":false,"evidence_basis":[],"decision":"C2"}""", "FORMAT"),
            ("trailing second object", Reply("C1", [FirstLine]) + "{}", "FORMAT"),
            ("extra markdown framing", "```json\n" + Reply("C1", [FirstLine]) + "\n```", "FORMAT")
        })
            await AssertFailure(check, name, draft, new FakeTransport(reply), "AI-DISAMBIGUATION-" + code);

        await AssertFailure(check, "token limited", draft, new FakeTransport(Reply("C1", [FirstLine]), finish: "length"), "AI-DISAMBIGUATION-LIMIT");
        await AssertFailure(check, "tool finish", draft, new FakeTransport(Reply("C1", [FirstLine]), finish: "tool_calls"), "AI-DISAMBIGUATION-INCOMPLETE");
        await AssertFailure(check, "redirect with a different destination", draft,
            new FakeTransport(Reply("C1", [FirstLine]), status: HttpStatusCode.Found), "AI-REDIRECT");
        foreach (var (connection, request, name) in new[]
        {
            (new AiConnection("https://remote.example.invalid/v1", "model", "synthetic"), draft, "remote endpoint"),
            (new AiConnection("http://localhost:11434/v1", "model", "", webSearch: true), draft, "web search on loopback"),
            (Local, draft with { User = "evidence changed" }, "altered user data"),
            (Local, draft with { System = "prompt rules changed" }, "altered prompt rules"),
            (Local, draft with { StructuredCandidateReview = true }, "conflicting distinct modes")
        })
        {
            var zero = new FakeTransport(Reply("C1", [FirstLine]));
            try
            {
                await AssistantClient.SendAsync(connection, request, null, default, zero);
                throw new Exception("Disambiguation accepted " + name);
            }
            catch (ArgumentException)
            {
                check(zero.Calls == 0, "disambiguation rejects " + name + " before transport");
            }
        }
    }

    static string Reply(string decision, IReadOnlyList<string> evidence, string? reason = null)
        => JsonSerializer.Serialize(new
        {
            decision, abstain = decision == "A0", evidence_basis = evidence, abstain_reason = reason
        });

    static async Task AssertFailure(Action<bool, string> check, string name, AiDraft draft, FakeTransport transport, string code)
    {
        int progress = 0;
        try
        {
            await AssistantClient.SendAsync(Local, draft, _ => progress++, default, transport);
            throw new Exception("Disambiguation accepted " + name);
        }
        catch (AiFailure failure)
        {
            check(failure.Code == code && !failure.Message.Contains("模型捏造的观察。", StringComparison.Ordinal)
                && progress == 0 && transport.Calls == 1, "disambiguation rejects " + name + " without raw output or retry");
        }
    }

    sealed class FakeTransport(string reply, Action<HttpRequestMessage>? inspect = null,
        string finish = "stop", HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        internal int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            inspect?.Invoke(request);
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    id = "test", @object = "chat.completion", created = 0, model = "local-test",
                    choices = new[] { new { index = 0, message = new { role = "assistant", content = reply }, finish_reason = finish } }
                }), Encoding.UTF8, "application/json")
            };
            if (status == HttpStatusCode.Found)
                response.Headers.Location = new Uri("https://remote.example.invalid/v1");
            return Task.FromResult(response);
        }
    }
}
