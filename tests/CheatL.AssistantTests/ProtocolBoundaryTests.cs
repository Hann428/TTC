using System.Net;
using System.Text;
using System.Text.Json;
using CheatL.Assistant;
using CheatL.Assistant.AgentTools;

namespace CheatL.AssistantTests;

internal static class ProtocolBoundaryTests
{
    const string Secret = "synthetic-only-credential";
    public static async Task Run(Action<bool, string> check)
    {
        void Test(bool ok, string detail) => check(ok, "protocol72 " + detail);
        foreach (var (tag, code, name) in new (string, string, string)[]
        {
            ("zh_CN","zh-CN","简体中文"), ("zh-Hant-HK","zh-TW","繁體中文"), ("en-GB","en-US","English"),
            ("JA","ja-JP","日本語"), ("ko_KR","ko-KR","한국어"), ("ru-RU","ru-RU","Русский"),
            ("es-ES","es-ES","Español"), ("ES_mx","es-ES","Español"), ("unknown","zh-CN","简体中文"),
            ("zh-HK","zh-TW","繁體中文"), (" ","zh-CN","简体中文")
        })
        {
            Test(AssistantLanguage.NormalizeCode(tag) == code, "locale " + tag);
            Test(AiDraft.Create(true,"test","",tag).System.Contains(name), "translation " + tag);
            Test(AiDraft.Create(false,"test","",tag).System.Contains(name), "chat " + tag);
            Test(GuideClient.Draft("test","",tag).System.Contains(name), "guide " + tag);
        }
        foreach (var spec in LocalTroubleshootAdvisor.Catalog)
        {
            var json = JsonSerializer.Serialize(new {question_id=spec.Id, tier=spec.Tier, diagnosis="说明",
                confidence="low", evidence_used=new[]{"测试"}, steps=new[]{"一","二"},
                recommended_action=spec.DefaultAction, risk_warning=""});
            bool Valid(string s) => LocalTroubleshootAdvisor.TryParseModelReply(s, spec, "offline", out _);
            Test(Valid(json), "valid " + spec.Id);
            Test(!Valid(json[..^1]), "truncated " + spec.Id);
            Test(!Valid(json.Replace("\"low\"", "[]")), "wrong type " + spec.Id);
            Test(!Valid(json.Replace("\"low\"", "\"high\",\"confidence\":\"low\"")), "duplicate " + spec.Id);
            Test(!Valid(json.Replace("\"low\"", "\"\"")), "empty confidence " + spec.Id);
        }
        const string route = """{"primary_route":"save","headline":"h","summary":"s","steps":["first","second"]}""";
        Test(LocalGameRouteAdvisor.TryParseModelReply(route,"test",out _), "route accepted");
        foreach (string bad in new[] {route[..^3], "[]", "null", route.Replace("\"h\"", "42"),
            route.Replace("\"h\"", "\"\\uD800\""), route.Replace("\"h\"", "\""+new string('x',35)+"\""),
            route.Replace("\"s\"", "\""+new string('x',97)+"\""), route.Replace(",\"second\"",""),
            route.Replace("\"s\"", "\"s\",\"extra\":1"), route.Replace("\"s\"", "\"a\",\"summary\":\"s\"")})
            Test(!LocalGameRouteAdvisor.TryParseModelReply(bad, "test", out _), "invalid route");
        foreach (string raw in new[]{"[]","null","{}", """{"model":"other","done":true}""",
            """{"done":false}""","""{"done":true,"done_reason":"length"}""",
            """{"done":false,"done":true,"message":{"content":"{\"0\":\"标签\"}"}}"""})
        {
            using var doc = JsonDocument.Parse(raw);
            try { LocalTrainerTranslator.ReadLabelsLenient(doc.RootElement,1,"m"); Test(false,"labels accepted"); }
            catch (JsonException) { Test(true,"invalid translator envelope"); }
            try { LocalFieldAdvisor.ReadAdvicesLenient(doc.RootElement,1,"m"); Test(false,"advisor accepted"); }
            catch (JsonException) { Test(true,"invalid field envelope"); }
        }
        await Proposals(Test);
        await Transport(Test);
        string root = Path.Combine(Path.GetTempPath(), "offline-protocol-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root,"missing.sqlite");
            Test(new DecisionIndexStore(path).TryReadMetadata() == null, "missing decision DB");
            Test(new L0PriorStore(path).GetRankingSnapshot().Status != L0PriorStatus.Available, "missing L0 DB");
            var exp = new LocalExperienceStore(path);
            Test(exp.QueryFieldExperiences("a").Count == 0 && exp.ListAllExperiences().Count == 0, "missing experience DB");
            Test(!Directory.EnumerateFileSystemEntries(root).Any(), "reads create no files");
            File.WriteAllText(path, "broken");
            Test(new DecisionIndexStore(path).TryReadMetadata() == null, "corrupt decision DB");
            Test(exp.QueryFieldExperiences("a").Count == 0 && File.ReadAllText(path)=="broken", "corrupt experience DB unchanged");
            Test(Directory.EnumerateFiles(root).Count() == 1, "no recovery sidecars");
            foreach(string raw in new[]{"{}", """{"Version":"2"}""", """{"Version":null}""",
                """{"Version":1,"Version":2,"Profiles":[]}""", """{"Version":2,"Profiles":[null]}"""})
            {
                File.WriteAllText(path, raw);
                try { new AiSettingsStore(path).Profiles(); Test(false,"invalid settings accepted"); }
                catch (InvalidDataException) { Test(File.ReadAllText(path)==raw,"bad settings preserved"); }
            }
        }
        finally { Directory.Delete(root,true); }
    }

    static async Task Proposals(Action<bool, string> test)
    {
        var dispatcher = new TtcToolDispatcher();
        string tool = TtcToolDispatcher.Catalog.First(x=>x.RiskLevel==TtcToolRiskLevel.Mutating).Name;
        int called=0;
        TtcPendingMutationProposal Make(string s) => new(Guid.NewGuid().ToString("N"),tool,"target","plan","undo",s);
        Task<string> Execute(TtcPendingMutationProposal p, CancellationToken t)
        { Interlocked.Increment(ref called); return Task.FromResult("{}"); }
        dispatcher.RegisterMutatingHandler(tool,Make,Execute);
        var req = new TtcToolCallRequest("call",tool,"{}");
        string id = (await dispatcher.DispatchFromModelAsync(req)).PendingProposal!.ProposalId;
        var results = await Task.WhenAll(Enumerable.Range(0,16).Select(_=>Task.Run(
            () => dispatcher.ExecuteApprovedProposalAsync(id,true))));
        test(called==1 && results.Count(x=>x.Status==TtcToolExecutionStatus.Succeeded)==1,"one confirmation wins");
        test((await dispatcher.DispatchFromModelAsync(req)).Status==TtcToolExecutionStatus.Rejected,"replayed call refused");
        dispatcher.ResetTurnBudget();
        id = (await dispatcher.DispatchFromModelAsync(req)).PendingProposal!.ProposalId;
        dispatcher.RegisterMutatingHandler(tool,Make,(_,_)=>throw new Exception(Secret));
        var result=await dispatcher.ExecuteApprovedProposalAsync(id,true);
        test(result.Status==TtcToolExecutionStatus.Rejected && !result.PayloadJson.Contains(Secret),"no rebinding");
        dispatcher.RegisterMutatingHandler(tool,Make,Execute);
        dispatcher.ResetTurnBudget();
        id=(await dispatcher.DispatchFromModelAsync(req)).PendingProposal!.ProposalId;
        try { await dispatcher.ExecuteApprovedProposalAsync(id,true,new CancellationToken(true)); test(false,"ignored cancellation"); }
        catch (OperationCanceledException) { test(called==1,"cancelled before executor"); }
        dispatcher.ResetTurnBudget();
        dispatcher.RegisterMutatingHandler(tool,s=>{dispatcher.ResetTurnBudget();return Make(s);},Execute);
        test((await dispatcher.DispatchFromModelAsync(req)).Status==TtcToolExecutionStatus.Rejected,"reset during build");
        dispatcher.RegisterMutatingHandler(tool,_=>throw new Exception(Secret), Execute);
        test(!(await dispatcher.DispatchFromModelAsync(req)).PayloadJson.Contains(Secret),"builder exception redacted");
    }

    static async Task Transport(Action<bool,string> test)
    {
        var c = new AiConnection("https://example.invalid/v1","test",Secret,true);
        var draft = AiDraft.Create(false,"q","");
        string Delta(string part) => "data: " + JsonSerializer.Serialize(new { id="demo", @object="chat.completion.chunk",
            created=0,model="m",choices=new[]{new {index=0,delta=new {role="assistant",content=part},finish_reason=(string?)null}}})+"\n\n";
        var stream = Delta("甲"+Secret[..9])+Delta(Secret[9..]+"乙");
        Mock Reply(string s) => new(_=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {Content=new StreamContent(new ChunkStream(Encoding.UTF8.GetBytes(s)))}));
        var parts = new List<string>();
        var answer = await AssistantClient.SendAsync(c,draft,parts.Add,default,Reply(stream+"data: [DONE]\n\n"));
        test(!answer.Text.Contains(Secret) && answer.Text.Contains("乙"),"fragment redaction final");
        test(parts.Count>=2 && parts.All(p=>!p.Contains(Secret[..9])),"fragment redaction progress");
        try { await AssistantClient.SendAsync(c,draft,null,default,Reply(stream)); test(false,"truncated stream accepted"); }
        catch(AiFailure e) { test(e.Code is "AI-STREAM-INCOMPLETE" or "AI-PROTOCOL","truncated stream"); }
        using var cts = new CancellationTokenSource();
        try { await ModelSelection.ListAsync(c,cts.Token,new Mock(_=>{cts.Cancel();return Task.FromCanceled<HttpResponseMessage>(cts.Token);}));
            test(false,"catalog cancellation ignored"); }
        catch(OperationCanceledException) { test(true,"caller cancellation"); }
        try { await ModelSelection.ListAsync(c,default,new Mock(_=>throw new TaskCanceledException(Secret)));
            test(false,"timeout ignored"); }
        catch(AiFailure e) { test(e.Code=="AI-MODELS-TIMEOUT" && !e.Message.Contains(Secret),"timeout translated"); }
        using var bad=JsonDocument.Parse("""{"status":"completed","output":{},"output":[]}""");
        try { GuideClient.Parse(bad.RootElement); test(false,"duplicate guide accepted"); }
        catch(AiFailure) { test(true,"duplicate guide rejected"); }
    }
}
