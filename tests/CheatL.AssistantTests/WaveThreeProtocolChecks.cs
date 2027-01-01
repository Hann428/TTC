using System.Net;
using System.Text;
using System.Text.Json;
using CheatL.Assistant;
using CheatL.Assistant.AgentTools;

namespace CheatL.AssistantTests;

internal static class WaveThreeProtocolChecks
{
    sealed class Pieces(byte[] data,int size) : MemoryStream(data)
    {
        public override bool CanSeek => false;
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(size,buffer.Length)]);
        public override int Read(byte[] buffer,int offset,int count) => base.Read(buffer,offset,Math.Min(size,count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default)
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }
    }

    internal static async Task Run(Action<bool,string> check)
    {
        void Test(bool ok,string detail) => check(ok,"wave3 protocol "+detail);
        const string key="wave3-offline-secret";
        var config=new AiConnection("https://offline.invalid/v1","fixture",key);
        var stream=new AiConnection(config.Endpoint,config.Model,key,true);
        var draft=AiDraft.Create(false,"question","reference");
        const string good="""{"id":"c","object":"chat.completion","created":0,"model":"fixture","choices":[{"index":0,"message":{"role":"assistant","content":"完成","reasoning_content":"private"},"finish_reason":"stop"}]}""";
        const string message="""{"type":"message","role":"assistant","model":"fixture","content":[{"type":"thinking","thinking":"private"},{"type":"text","text":"完"},{"type":"text","text":"成"}],"stop_reason":"end_turn"}""";
        static HttpResponseMessage Reply(string value,int code=200) => new((HttpStatusCode)code)
            {Content=new StringContent(value,Encoding.UTF8,"application/json")};
        static Mock Sse(string data,int size) => new(_=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {Content=new StreamContent(new Pieces(Encoding.UTF8.GetBytes(data),size))}));
        const string native="data: {\"id\":\"c\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":\"fixture\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"甲😀乙\"},\"finish_reason\":null}]}\n\ndata: [DONE]\n\n";
        const string claude=": keepalive\r\n\r\nevent: message_start\r\ndata: {\"type\":\"message_start\",\"message\":{\"role\":\"assistant\",\"model\":\"fixture\"}}\r\n\r\n"+
            "data: {\"type\":\"content_block_delta\",\r\ndata: \"delta\":{\"type\":\"text_delta\",\"text\":\"甲😀乙\"}}\r\n\r\n"+
            "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"}}\r\n\r\ndata: {\"type\":\"message_stop\"}\r\n\r\n";
        foreach (string value in new[]{native, native.Replace("\"content\":","\"reasoning_content\":\"private\",\"content\":"),claude})
        foreach (int chunk in new[] {1,2,3,7,17})
        {
            var trace=new List<string>();
            var result=await AssistantClient.SendAsync(stream,draft,trace.Add,default,Sse(value,chunk));
            Test(result.Text=="甲😀乙" && !result.Limited && trace.Last()==result.Text,"incremental split "+chunk);
        }
        foreach (string value in new[]{good,message})
        {
            var result=await AssistantClient.SendAsync(config,draft,null,default,new Mock(_=>Task.FromResult(Reply(value))));
            Test(result.Text=="完成" && !result.Limited,"no private reasoning");
        }
        foreach (string value in new[]{claude[..claude.LastIndexOf("data:",StringComparison.Ordinal)],
            native[..native.LastIndexOf("data:",StringComparison.Ordinal)],
            "data: {\"type\":\"error\",\"message\":\""+key+"\"}\n\n",
            "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"input_json_delta\"}}\n\n"})
        {
            var transport=Sse(value,1);
            try { await AssistantClient.SendAsync(stream,draft,null,default,transport); Test(false,"incomplete stream"); }
            catch (AiFailure e) { Test(!e.ToString().Contains(key) && transport.Calls==1,"no stream retry or disclosure"); }
        }

        string fence=new((char)96,3);
        foreach (string lang in new[] {"json","JSON",""})
        {
            string body=fence+lang+"\r\n{\"v\":1}\r\n"+fence;
            Test(AssistantProtocol.UnwrapJson(body)=="{\"v\":1}","one strict fenced value");
        }
        foreach(string value in new[]{"json\n{}", "json\n{", "xml\n{}\n"+fence, "json\n{\"a\":1,\"a\":2}\n"+fence,
            "json\n{}\n"+fence+"\nextra", "json\n{}\n"+fence+"\n"+fence+"json\n{}\n"+fence})
        {
            try { AssistantProtocol.UnwrapJson(fence+value); Test(false,"malformed data"); }
            catch(AiFailure e) { Test(e.Code=="AI-JSON-FENCE","reject ambiguous fence"); }
        }
        string fenced=fence+"json\n{\"v\":1}\n"+fence;
        var translated=await AssistantClient.SendAsync(config,AiDraft.CreateTtcTable("test",""),null,default,
            new Mock(_=>Task.FromResult(Reply(good.Replace("\"完成\"",JsonSerializer.Serialize(fenced))))));
        Test(translated.Text=="{\"v\":1}","table draft extraction");

        foreach (int code in new[]{429,500,502,503,504,400,401,409,501})
        {
            using var response=Reply("{}",code);
            bool transient=code is 429 or 500 or 502 or 503 or 504;
            Test((CompatibleChatHandler.RetryDelay(response,0)!=null)==transient
                && CompatibleChatHandler.RetryDelay(response,2)==null,"retry bound "+code);
        }
        int attempt=0;
        var bodies=new List<string>();
        var recover=new Mock(async request=>
        {
            bodies.Add(await request.Content!.ReadAsStringAsync());
            return attempt++ switch {0=>Reply("{}",429),1=>Reply("{}",503),_=>Reply(good)};
        });
        var answer=await AssistantClient.SendAsync(config,draft,null,default,recover);
        Test(answer.Text=="完成" && recover.Calls==3 && bodies.Distinct().Count()==1,"bounded retry, same payload");
        using var tooLong=Reply("{}",429);
        tooLong.Headers.RetryAfter=new(TimeSpan.FromMinutes(1));
        Test(CompatibleChatHandler.RetryDelay(tooLong,0)==null,"no premature retry");
        using var stop=new CancellationTokenSource();
        var cancel=new Mock(_=>{stop.CancelAfter(10);return Task.FromResult(Reply("{}",503));});
        try { await AssistantClient.SendAsync(config,draft,null,stop.Token,cancel); Test(false,"late retry"); }
        catch(OperationCanceledException) { Test(cancel.Calls==1,"cancel backoff"); }
        string[] tools=TtcToolDispatcher.Catalog.Where(t=>t.RiskLevel==TtcToolRiskLevel.Mutating).Take(2).Select(t=>t.Name).ToArray();
        Test(!TtcToolDispatcher.IsConsistentBatch(tools),"two mutations refused");
        Test(TtcToolDispatcher.IsConsistentBatch([tools[0]]),"single proposal allowed");
        var gate=new TtcToolDispatcher();
        int id=0,runs=0;
        foreach (var tool in tools)
            gate.RegisterMutatingHandler(tool,args=>new("ticket-"+(++id),tool,"test","preview","undo",args),
                (_,_)=>{runs++;return Task.FromResult("{}");});
        const string a="""{"target":"counter","scope":"fixture"}""";
        var first=await gate.DispatchFromModelAsync(new("1",tools[0],a));
        Test(first.PendingProposal!=null && runs==0,"no implicit action");
        Test((await gate.DispatchFromModelAsync(new("1",tools[1],a))).PendingProposal==null,"call ID replay");
        Test((await gate.DispatchFromModelAsync(new("2",tools[1],a))).PendingProposal==null,"same target conflict");
        var approved=await gate.ExecuteApprovedProposalAsync(first.PendingProposal!.ProposalId,true);
        Test(approved.Status==TtcToolExecutionStatus.Succeeded && runs==1,"first acceptance");
        Test((await gate.ExecuteApprovedProposalAsync(first.PendingProposal.ProposalId,true)).Status==
             TtcToolExecutionStatus.Rejected && runs==1,"one time approval");
        gate.ResetTurnBudget();
        id=0;
        Test((await gate.DispatchFromModelAsync(new("1",tools[0],a))).PendingProposal==null,"stale proposal ID");
    }
}
