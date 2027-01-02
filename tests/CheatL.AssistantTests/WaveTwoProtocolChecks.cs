using System.Net;
using System.Text;
using System.Text.Json;
using CheatL.Assistant;
using CheatL.Assistant.AgentTools;

namespace CheatL.AssistantTests;

internal static class WaveTwoProtocolChecks
{
    internal static async Task Run(Action<bool,string> check)
    {
        void Test(bool ok,string detail) => check(ok,"wave2 assistant "+detail);
        var dispatcher = new TtcToolDispatcher();
        string tool = TtcToolDispatcher.Catalog.First(t => t.RiskLevel == TtcToolRiskLevel.Mutating).Name;
        int builds=0;
        dispatcher.RegisterMutatingHandler(tool, json =>
        {
            builds++;
            return new("draft",tool,"fixture","preview","rollback",json);
        }, (_,_) => throw new InvalidOperationException("executor forbidden"));
        foreach (var raw in new[] { "", "[]","null","1","{","{\"x\":1,\"x\":2}",
            "{\"nested\":[{\"x\":1,\"X\":2}]}","{\"x\":\"\\uD800\"}", "{\"x\":\"\\u202e\"}",
            "{\"x\":\""+new string('a',16385)+"\"}" })
        {
            var result=await dispatcher.DispatchFromModelAsync(new("test",tool,raw));
            Test(result.Status==TtcToolExecutionStatus.Rejected && result.PendingProposal==null && builds==0,
                "invalid arguments never reach builder");
        }
        int caseNumber=0;
        foreach (var bad in new[] {"", " ", "name\u202e", "mask\0",new string('x',4097)})
        {
            dispatcher.RegisterMutatingHandler(tool,json=>new("demo",tool,bad,"change","undo",json),
                (_,_)=>throw new InvalidOperationException());
            Test((await dispatcher.DispatchFromModelAsync(new("invalid-"+(++caseNumber),tool,"{}"))).Status==
                TtcToolExecutionStatus.Rejected,"misleading target refused");
        }
        dispatcher.RegisterMutatingHandler(tool,_=>new("demo",tool,"target","change","undo","{\"other\":1}"),
            (_,_)=>throw new InvalidOperationException());
        Test((await dispatcher.DispatchFromModelAsync(new("call",tool,"{}"))).PendingProposal==null,"argument substitution");

        const string secret="synthetic-wave-two-secret";
        var connection=new AiConnection("https://offline.invalid/v1","fixture",secret,true);
        var draft=AiDraft.Create(false,"question","reference");
        foreach (var factory in new Func<AiDraft>[]
        {
            ()=>AiDraft.Create(false,"test",new string('字',AiDraft.MaxInputChars+1)),
            ()=>AiDraft.Create(true,new string('X',AiDraft.MaxInputChars+1),""),
            ()=>AiDraft.CreateTtcTable("test",new string('Y',AiDraft.MaxInputChars+1))
        })
        {
            try { factory(); Test(false,"oversize draft"); }
            catch (ArgumentException) { Test(true,"reject rather than silently truncate"); }
        }
        int sent=0;
        using var offline=new Mock(_=>{sent++;throw new HttpRequestException(secret);});
        try { await AssistantClient.SendAsync(connection,new("system",new string('x',AssistantClient.PreviewLimit+1)),null,default,offline);
            Test(false,"oversize preview accepted"); }
        catch (ArgumentException) { Test(sent==0,"preview checked before transport"); }
        try { await AssistantClient.SendAsync(connection,draft,null,default,offline); Test(false,"transport error expected"); }
        catch (AiFailure e) { Test(!e.ToString().Contains(secret) && e.Code.StartsWith("AI-"),"redacted transport failure"); }

        string Delta(string text) => "data: "+JsonSerializer.Serialize(new {id="test",@object="chat.completion.chunk",
            created=0,model="fixture",choices=new[]{new {index=0,delta=new {role="assistant",content=text},finish_reason=(string?)null}}})+"\n\n";
        Mock Reply(string s)=>new(_=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {Content=new StreamContent(new ChunkStream(Encoding.UTF8.GetBytes(s)))}));
        var trace=new List<string>();
        using var cancellation=new CancellationTokenSource();
        try
        {
            await AssistantClient.SendAsync(connection,draft,s=>{trace.Add(s);cancellation.Cancel();},cancellation.Token,
                Reply(Delta("ok"+secret[..8])+Delta(secret[8..])+"data: [DONE]\n\n"));
            Test(false,"stream ignored caller cancel");
        }
        catch(OperationCanceledException) { Test(trace.Count>0 && trace.All(s=>!s.Contains(secret[..8])),"cancel mid-delta"); }
        try
        {
            await AssistantClient.SendAsync(connection,draft,null,default,Reply(Delta("abc"+secret)));
            Test(false,"missing terminal marker");
        }
        catch(AiFailure e) { Test(!e.Message.Contains(secret),"incomplete stream contains no credentials"); }
        string longContent=new string('x',AssistantClient.OutputLimit-5)+secret;
        var limited=await AssistantClient.SendAsync(connection,draft,null,default,Reply(Delta(longContent)+"data: [DONE]\n\n"));
        Test(limited.Limited && !limited.Text.EndsWith(secret[..5],StringComparison.Ordinal),"no partial secret at output limit");

        var temp=Directory.CreateTempSubdirectory("ttc-wave2-prior-");
        try
        {
            string file=Path.Combine(temp.FullName,"prior.sqlite");
            var store=new L0PriorStore(file);
            Test(store.Query("unknown","",[]).Status==L0PriorStatus.Unavailable && !File.Exists(file),"no creation");
            File.WriteAllBytes(file,"offline-fixture"u8.ToArray());
            foreach (string ext in new[]{"-wal","-shm","-journal"})
            {
                string sidecar=file+ext;
                File.WriteAllText(sidecar,"unchanged");
                Test(store.Query("unknown","",[]).Status==L0PriorStatus.Unavailable
                     && File.ReadAllText(file)=="offline-fixture" && File.ReadAllText(sidecar)=="unchanged","read-only fallback "+ext);
                File.Delete(sidecar);
            }
        }
        finally { temp.Delete(true); }
    }
}
