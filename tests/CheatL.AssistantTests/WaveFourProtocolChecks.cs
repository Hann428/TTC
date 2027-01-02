using System.Net;
using System.Text;
using System.Text.Json;
using CheatL.Assistant;

namespace CheatL.AssistantTests;

internal static class WaveFourProtocolChecks
{
    sealed class Pieces(byte[] bytes,int step) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override int Read(byte[] buffer,int offset,int count) => base.Read(buffer,offset,Math.Min(count,step));
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length,step)]);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default)
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }
    }

    const string Key="offline-placeholder-value";
    const string Request="最近的请求 😀";
    const string SystemText="Keep this system rule.";
    const string Tool="summarize";
    const string Args="""{"label":"雪山😀","count":42}""";
    static string Json(object value) => JsonSerializer.Serialize(value,new JsonSerializerOptions
        {Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping});
    static string Event(object value) => "data: "+Json(value)+"\r\n\r\n";
    static object Function(string id,object args,string name=Tool) => new {type="function",id,function=new {name,arguments=args}};
    static string Open(object[] calls,string? reason="tool_calls",string? content=null) =>
        Json(new { id="turn",model="model",choices=new[]{new {index=0,finish_reason=reason,
            message=new {role="assistant",content,reasoning_content="hidden",tool_calls=calls}}}});
    static string Frame(object delta,string? finish=null) =>
        Event(new { id="turn",model="model",choices=new[]{new { index=0,delta,finish_reason=finish }}});
    static string Fragment(int index,string arguments) =>
        Frame(new {tool_calls=new[]{new {index,function=new {arguments}}}});
    static readonly AiDraft Draft = new(SystemText,Request);
    static AiConnection Config(bool stream,bool local=false) =>
        new(local?"http://127.0.0.1:19876/v1":"https://offline.invalid/v1","model",Key,stream);
    static Mock Response(string value,int step=2) => new(_=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content=new StreamContent(new Pieces(Encoding.UTF8.GetBytes(value),step)) }));

    internal static async Task Run(Action<bool,string> check)
    {
        void Test(bool ok,string detail) => check(ok,"wave4 protocol "+detail);
        void Refuse(Action action,string label)
        {
            try { action(); Test(false,label); }
            catch (ArgumentException) { Test(true,label); }
        }
        async Task Reject(string wire,bool stream,string label,AiDraft? request=null)
        {
            var http=Response(wire,3);
            try
            {
                await AssistantClient.SendAsync(Config(stream),request ?? Draft,null,default,http);
                Test(false,label);
            }
            catch (AiFailure failure)
            {
                Test(http.Calls==1 && !failure.ToString().Contains(Key,StringComparison.Ordinal),label);
            }
        }

        string source = Json(new {status="ready",count=27,ok=true,data=new string('值',20_000)});
        var pair = new ToolExchange("a1",Tool,"{}","a1",source);
        var recent = new ConversationTurn("latest","done",[pair]);
        var old = new ConversationTurn(new string('a',12_000),new string('b',12_000),[pair with {CallId="old",ResultCallId="old"}]);
        foreach (var cap in new[] {3072,4096,8192,16384})
        {
            var draft = AssistantContextBudget.CreateConversation(SystemText,Request,[old,recent],cap);
            Test(draft.System==SystemText && draft.User.EndsWith(Request,StringComparison.Ordinal)
                && AssistantContextBudget.Estimate(draft.System,draft.User)+2048<=cap, "system/intent budget "+cap);
            Test(draft.Preview==AssistantContextBudget.CreateConversation(SystemText,Request,[old,recent],cap).Preview
                && draft.OmittedTurns==(cap==3072 ? 1 : 0),"repeat selection "+cap);
            using var json=JsonDocument.Parse(draft.User.Split('\n')[1-draft.OmittedTurns]);
            var block=json.RootElement.GetProperty("exchanges")[0];
            Test(block.GetProperty("tool_call").GetProperty("arguments").GetString() == pair.ArgumentsJson,
                "keep original call arguments "+cap);
            Test(block.GetProperty("tool_call").GetProperty("id").GetString()=="a1" &&
                 block.GetProperty("tool_result").GetProperty("id").GetString()=="a1" &&
                 block.GetProperty("summarized").GetBoolean(), "pair integrity "+cap);
            using var brief=JsonDocument.Parse(block.GetProperty("tool_result").GetProperty("content").GetString()!);
            Test(brief.RootElement.GetProperty("count").GetInt32()==27 &&
                brief.RootElement.GetProperty("status").GetString()=="ready" && !brief.RootElement.TryGetProperty("data",out _),
                "summary key retention "+cap);
        }
        foreach (var item in new[] {pair with {Name=" "},pair with {CallId="bad id"},pair with {ResultCallId="another"},
            pair with {ArgumentsJson="{"},pair with {ArgumentsJson="""{"x":0,"X":1}"""} })
            Refuse(()=>AssistantContextBudget.CreateConversation(SystemText,Request,[recent with {Exchanges=[item]}]),"invalid exchange");
        Refuse(()=>AssistantContextBudget.CreateConversation(SystemText,Request,[recent,recent]),"duplicate exchange");
        Refuse(()=>AssistantContextBudget.CreateConversation(SystemText,Request,[recent],2200),"cannot split required pair");
        Refuse(()=>AssistantContextBudget.CreateConversation(SystemText,new string('中',45000),[]),"cannot trim request");
        Refuse(()=>AssistantContextBudget.CreateConversation(SystemText,Request,
            [recent with { Exchanges=Enumerable.Repeat(pair,9).ToArray() }]),"tool exchange bound");
        Test(AssistantContextBudget.Estimate("","雪😀")-AssistantContextBudget.Estimate("","")==7,"UTF-8 accounting");
        Test(AssistantContextBudget.Summarize("small")=="small","small result unchanged");
        Test(AssistantContextBudget.Summarize(new string('x',600000),128).Length<=128,"oversized data bounded");
        var references = AiDraft.Create(false,Request,new string('前',45000)+"\nrecent");
        Test(references.User.Contains("recent") && references.User.Contains(Request) &&
            references.User.Contains("已省略") && !references.User.Contains('前'),"whole references trimmed before preview");
        var tagged = AiDraft.Create(false,Request,"<tool_call>"+new string('句',45000)+"\n<tool_result>");
        Test(!tagged.User.Contains("<tool_") && tagged.User.Contains(Request),"no half of a raw exchange");
        var blocked=Response("");
        Refuse(()=>AssistantClient.SendAsync(Config(false),new(SystemText,new string('界',45000)),null,default,blocked)
            .GetAwaiter().GetResult(),"unbudgeted direct request");
        Test(blocked.Calls==0,"budget checked before transport");

        var verifyDraft=AssistantContextBudget.CreateConversation(SystemText,Request,[old,recent],3072);
        var capture = new Mock(async req =>
        {
            using var body = JsonDocument.Parse(await req.Content!.ReadAsStringAsync());
            var messages = body.RootElement.GetProperty("messages");
            Test(messages.GetArrayLength()==2 && messages[0].GetProperty("content").GetString()==verifyDraft.System &&
                messages[1].GetProperty("content").GetString()==verifyDraft.User && !body.RootElement.TryGetProperty("tools",out _),
                "trimmed preview is the transmitted data");
            return new(HttpStatusCode.OK) { Content = new StringContent(Open([],"stop","ok")) };
        });
        var verified = await AssistantClient.SendAsync(Config(false),verifyDraft,null,default,capture);
        Test(verified.Text=="ok" && capture.Calls==1,"trim transport once");
        string open=Open([Function("a1",Args)]);
        string claude=Json(new {type="message",role="assistant",model="model",stop_reason="tool_use",
            content=new object[] {new {type="thinking",thinking="hidden"},new {type="tool_use",id="a1",name=Tool,
                input=new {label="雪山😀",count=42}}}});
        string local=Json(new {model="model",message=new {role="assistant",content="",
            tool_calls=new[]{new {function=new {name=Tool,arguments=new {label="雪山😀",count=42}}}}},done=true});
        string begin=Frame(new {role="assistant",tool_calls=new[]{new {index=0,id="a1",type="function",
            function=new { name=Tool,arguments="" }}}});
        string end=Frame(new {},"tool_calls")+"data: [DONE]\n\n";
        string openStream=begin+Fragment(0,Args[..4])+Fragment(0,Args[4..])+end;
        string startC=Event(new {type="message_start",message=new {role="assistant",model="model"}})+
            Event(new {type="content_block_start",index=1,content_block=new {type="tool_use",id="a1",name=Tool,input=new {}}});
        string PieceC(string fragment) => Event(new {type="content_block_delta",index=1,
            delta=new {type="input_json_delta",partial_json=fragment}});
        string closeC=Event(new {type="content_block_stop",index=1});
        string endC=Event(new {type="message_delta",delta=new {stop_reason="tool_use"}})+Event(new {type="message_stop"});
        string claudeStream=startC+PieceC(Args[..3])+PieceC(Args[3..])+closeC+endC;
        foreach (var (wire,stream,loopback) in new[]
        {
            (open,false,false),(Open([Function("a1",new {label="雪山😀",count=42})],"stop",""),false,false),
            (claude,false,false),(local,false,true),(openStream,true,false),(claudeStream,true,false),(local+"\n",true,true)
        })
        foreach (int step in new[] {1,5,23})
        {
            var mock=Response(wire,step);
            var result=await AssistantClient.SendAsync(Config(stream,loopback),Draft,null,default,mock);
            Test(result.ToolPreviews is [{ Name: Tool }] && !result.Text.Contains("<tool_call") &&
                !result.Text.Contains("hidden") && !result.Limited && mock.Calls==1,"inert preview "+step);
            using var args=JsonDocument.Parse(result.ToolPreviews[0].ArgumentsJson);
            Test(args.RootElement.GetProperty("label").GetString()=="雪山😀" &&
                args.RootElement.GetProperty("count").GetInt32()==42,"reassembled arguments "+step);
        }
        var multi=begin+Frame(new {tool_calls=new[]{new {index=1,id="a2",function=new {name="list",arguments="{"}}}})+
            Fragment(0,"{")+Fragment(1,"}")+Fragment(0,"}")+end;
        var both=await AssistantClient.SendAsync(Config(true),Draft,null,default,Response(multi));
        Test(both.ToolPreviews is [{Id:"a1",ArgumentsJson:"{}"},{Id:"a2",ArgumentsJson:"{}"}],"interleaved streams");

        string ndjson=Json(new {model="fixture",message=new {content="甲",thinking="hidden"},done=false})+"\n"+
            Json(new {model="fixture",message=new {content="😀"},done=true,done_reason="stop"});
        var nd=await AssistantClient.SendAsync(Config(true,true),Draft,null,default,Response(ndjson,1));
        Test(nd.Text=="甲😀" && nd.ToolPreviews.Count==0 && !nd.Limited,"local NDJSON done and hidden thought");
        var parts=Json(new {choices=new[]{new {index=0,message=new {role="assistant",
            content=new[]{new {type="text",text="first"},new {type="output_text",text="second"}}},finish_reason="stop"}}});
        Test((await AssistantClient.SendAsync(Config(false),Draft,null,default,Response(parts))).Text=="firstsecond",
            "content parts");
        foreach (string value in new[] {"{", "null", "[]","{\"a\":1,\"A\":2}","{\"a\":1,\"a\":2}",
            "{\"k\":\""+Key+"\"}", "{\"x\":\"\\u006Fffline-placeholder-value\"}", "{\"x\":\""+new string('a',16385)+"\"}"})
            await Reject(Open([Function("call",value)]),false,"invalid tool data");
        foreach (var value in new[]
        {
            Open([Function("a1",Args),Function("a1","{}")]),
            Open([Function(" ",Args)]),Open([Function("a1",Args,"bad name")]),
            Open([Function("a1",Args)],"length"),Open([Function("a1",Args)],"tool_calls","<tool_call>{}</tool_call>"),
            Open(Enumerable.Range(0,9).Select(i=>Function("x"+i,"{}")).ToArray()),
            Open([Function("a1","{}")],null), Open([]),local.Replace("true","false"),
            open.Replace("\"choices\":","\"done\":true,\"choices\":")
        }) await Reject(value,false,"conflict or invalid envelope");
        foreach (string broken in new[] {begin+Fragment(0,Args),begin+begin+end,begin+Fragment(0,"{")+end,
            begin+Fragment(0,Args)+"data: [DONE]\n\n",startC+PieceC(Args)+endC,startC+PieceC(Args)+closeC+closeC+endC,
            startC+closeC+PieceC(Args)+endC,startC+PieceC(Args)+closeC+endC[..endC.LastIndexOf("data:",StringComparison.Ordinal)],
            openStream.Replace("tool_calls\"}","length\"}"),startC+openStream,begin+Fragment(0,"{}")+Fragment(0,"{}")+end})
            await Reject(broken,true,"incomplete stream or replay");
        await Reject(Frame(new {},"stop")+Frame(new {content="late"},"stop")+"data: [DONE]\n\n",true,"second terminal frame");
        await Reject(Open([],"unexpected","x"),false,"unknown stop reason");
        await Reject(begin+string.Concat(Enumerable.Repeat(Fragment(0," "),1025))+end,true,"fragment budget");
        await Reject(Open(Enumerable.Range(0,5).Select(i=>Function("z"+i,Json(new {value=new string('x',14000)}))).ToArray()),
            false,"aggregate argument budget");
        var replay=AssistantContextBudget.CreateConversation(SystemText,Request,[old,recent],3072);
        await Reject(open,false,"prior turn id",replay);
        await Reject(Open([Function("old","{}")]),false,"omitted turn id",replay);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var offline=Response(openStream);
        try { await AssistantClient.SendAsync(Config(true),Draft,null,cts.Token,offline); Test(false,"cancel before send"); }
        catch (OperationCanceledException) { Test(offline.Calls==0,"cancel before transport"); }
        using var cancel = new CancellationTokenSource();
        var progress = Frame(new {content="partial"})+openStream;
        try
        {
            await AssistantClient.SendAsync(Config(true),Draft,_=>cancel.Cancel(),cancel.Token,Response(progress,1));
            Test(false,"cancel after progress");
        }
        catch (OperationCanceledException) { Test(cancel.IsCancellationRequested,"cancellation prevents tool publication"); }
        var unavailable = new Mock(_=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        try { await AssistantClient.SendAsync(Config(false,true),Draft,null,default,unavailable); Test(false,"local service absent"); }
        catch (AiFailure) { Test(unavailable.Calls==1,"loopback retry disabled"); }
    }
}
