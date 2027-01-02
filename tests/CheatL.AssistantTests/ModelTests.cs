using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CheatL.Assistant;

static class ModelTests
{
    public static async Task Run(Action<bool,string> check)
    {
        const string key="synthetic-model-credential";
        string longKey=new('k',512);check(!ModelSelection.CleanReported("prefix"+longKey+"suffix",longKey).Contains(new string('k',100)),"credential echoes are removed before truncating model/catalog/source labels");
        const string response="""{"id":"chat-test","object":"chat.completion","created":0,"model":"service-reported-snapshot","choices":[{"index":0,"message":{"role":"assistant","content":"正常回复","reasoning_content":"private reasoning is not final text"},"finish_reason":"stop"}]}""";
        foreach(string effort in new[]{"low","high","max"})
        {
            var c=new AiConnection("https://api.deepseek.com","deepseek-flash",key,thinking:"enabled",effort:effort);
            var mock=new Mock(async request=>{
                using var json=JsonDocument.Parse(await request.Content!.ReadAsStringAsync());var payload=json.RootElement;
                check(payload.GetProperty("thinking").GetProperty("type").GetString()=="enabled" && payload.GetProperty("reasoning_effort").GetString()==effort,"real SDK serialization carries explicit DeepSeek thinking/effort: "+effort);
                return new(HttpStatusCode.OK){Content=new StringContent(response,Encoding.UTF8,"application/json")};
            });
            var result=await AssistantClient.SendAsync(c,AiDraft.Create(false,"问题",""),null,default,mock);
            check(result.ReportedModel=="service-reported-snapshot" && result.Text=="正常回复","service model distinct from requested alias; reasoning text not exposed as answer: "+effort);
        }
        var disabled=new AiConnection("https://api.deepseek.com/v1","deepseek-flash",key,thinking:"disabled");
        var offMock=new Mock(async request=>{
            using var json=JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            check(json.RootElement.GetProperty("thinking").GetProperty("type").GetString()=="disabled" && !json.RootElement.TryGetProperty("reasoning_effort",out _),"thinking off sends no contradictory effort");
            return new(HttpStatusCode.OK){Content=new StringContent(response)};
        });
        await AssistantClient.SendAsync(disabled,AiDraft.Create(false,"问",""),null,default,offMock);
        var generic=new AiConnection("https://other.invalid/v1","custom-model",key);
        var genericMock=new Mock(async request=>{
            string payload=await request.Content!.ReadAsStringAsync();check(!payload.Contains("thinking") && !payload.Contains("reasoning_effort"),"generic default path does not silently inherit DeepSeek parameters");
            return new(HttpStatusCode.OK){Content=new StringContent(response.Replace("\"model\":\"service-reported-snapshot\",",""))};
        });
        var noModel=await AssistantClient.SendAsync(generic,AiDraft.Create(false,"问",""),null,default,genericMock);
        check(noModel.ReportedModel=="","missing service model is not replaced by requested alias");
        foreach(var bad in new[]{new AiConnection(generic.Endpoint,generic.Model,key,thinking:"enabled",effort:"high"),new AiConnection(disabled.Endpoint,disabled.Model,key,thinking:"disabled",effort:"high"),new AiConnection(disabled.Endpoint,disabled.Model,key,thinking:"enabled",effort:"ultra")})
        {try{bad.Validate();throw new Exception("invalid parameters accepted");}catch(ArgumentException){check(true,"unsupported protocol or contradictory/unmapped effort rejected before network");}}
        var explicitGateway=new AiConnection(generic.Endpoint,"deepseek-flash",key,thinking:"enabled",effort:"low",parameterProtocol:"deepseek");
        check(ModelSelection.IsDeepSeek(explicitGateway),"a gateway requires explicit DeepSeek-compatible protocol; no model-name guessing");
        foreach(string effort in new[]{"none","low","high","max"})
        {
            var c=new AiConnection(disabled.Endpoint,"deepseek-v4-pro",key,webSearch:true,thinking:effort=="none"?"disabled":"enabled",effort:effort=="none"?"default":effort);
            var mock=new Mock(async request=>{
                using var json=JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                check(json.RootElement.GetProperty("reasoning").GetProperty("effort").GetString()==effort,"Responses guide maps explicit thinking choice to reasoning.effort: "+effort);
                const string guide="""{"status":"completed","model":"reported-pro-model","output":[{"type":"web_search_call","status":"completed"},{"type":"message","content":[{"type":"output_text","text":"攻略","annotations":[{"type":"url_citation","url":"https://example.org/guide","title":"来源"}]}]}]}""";
                return new(HttpStatusCode.OK){Content=new StringContent(guide)};
            });
            var guideAnswer=await GuideClient.SearchAsync(c,GuideClient.Draft("游戏攻略",""),default,mock);
            check(guideAnswer.ReportedModel=="reported-pro-model","guide receipt retains service-reported model: "+effort);
        }
        const string sse="data: {\"id\":\"chat-test\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":\"stream-reported-model\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"回复\"},\"finish_reason\":null}]}\n\ndata: [DONE]\n\n";
        var streamMock=new Mock(_=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(sse,Encoding.UTF8,"text/event-stream")}));
        var streamed=await AssistantClient.SendAsync(new(generic.Endpoint,generic.Model,key,true),AiDraft.Create(false,"问",""),null,default,streamMock);
        check(streamed.ReportedModel=="stream-reported-model" && streamed.Text=="回复","SSE captures service-reported model independently of requested alias");
        var exhausted=new Mock(_=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(response.Replace("\"content\":\"正常回复\"","\"content\":\"\"").Replace("\"finish_reason\":\"stop\"","\"finish_reason\":\"length\""))}));
        try{await AssistantClient.SendAsync(generic,AiDraft.Create(false,"问",""),null,default,exhausted);throw new Exception("empty exhausted answer accepted");}catch(AiFailure failure){check(failure.Code=="AI-OUTPUT-LIMIT","reasoning exhausting the bounded output budget has actionable feedback instead of a generic protocol failure");}

        const string catalog="""{"data":[{"id":"deepseek-flash","name":"Service Declared Flash","effort":{"supported_levels":["low","high","max","ultra"],"default_level":"high"}},{"id":"custom-model"},{"id":"custom-model"}]}""";
        var listMock=new Mock(request=>{
            check(request.Method==HttpMethod.Get && request.RequestUri!.AbsoluteUri=="https://other.invalid/v1/models" && request.Headers.Authorization?.Parameter==key && request.Content==null,"model discovery only sends GET/models with current destination credential and no question");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(catalog)});
        });
        var models=await ModelSelection.ListAsync(new(generic.Endpoint,"",key),default,listMock);
        check(models.Count==2 && models[0].Name=="Service Declared Flash" && models[0].Efforts.SequenceEqual(new[]{"low","high","max"}) && models[0].DefaultEffort=="high","catalog metadata preserved as declarations; duplicate IDs and unsupported effort labels filtered");
        using(var cancel=new CancellationTokenSource())
        {
            var late=new Mock(_=>{cancel.Cancel();return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(catalog)});});
            try{await ModelSelection.ListAsync(generic,cancel.Token,late);throw new Exception("late catalog accepted");}catch(OperationCanceledException){check(true,"canceled catalog cannot publish late choices");}
        }
        var largeValidPayload = new StringBuilder("{\"data\":[");
        for (int i = 0; i < 600; i++)
        {
            if (i > 0) largeValidPayload.Append(',');
            largeValidPayload.Append("{\"id\":\"openrouter/model-").Append(i).Append("\",\"name\":\"").Append(new string('M', 1800)).Append("\"}");
        }
        largeValidPayload.Append("]}");
        string openRouterLike = largeValidPayload.ToString();
        check(Encoding.UTF8.GetByteCount(openRouterLike) > 1_000_000, "test OpenRouter-like catalog exceeds 1 MiB");
        var largeCatalogMock = new Mock(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(openRouterLike, Encoding.UTF8, "application/json") }));
        var largeCatalog = await ModelSelection.ListCatalogAsync(generic, default, largeCatalogMock);
        check(largeCatalog.Models.Count == 600 && !largeCatalog.Truncated, "catalog allows >512 KiB OpenRouter-style responses up to 8 MiB");

        var tooLarge=new Mock(_=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(new string('x',(int)ModelSelection.CatalogByteLimit+1))}));
        try{await ModelSelection.ListAsync(generic,default,tooLarge);throw new Exception("large catalog accepted");}catch(AiFailure failure){check(failure.Code=="AI-SIZE","catalog still enforces 8 MiB pre-parse response byte budget");}
        var failed=new Mock(_=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized){Content=new StringContent(key)}));
        try{await ModelSelection.ListAsync(generic,default,failed);throw new Exception("catalog failure accepted");}catch(AiFailure failure){check(!failure.Message.Contains(key) && failed.Calls==1,"catalog failures never expose raw error body or retry another service");}

        var path=Path.Combine(Path.GetTempPath(),"CheatL-MultiApiTest-"+Guid.NewGuid().ToString("N"),"settings.json");
        var store=new AiSettingsStore(path);
        try
        {
            var c1=new AiConnection("https://api.deepseek.com","deepseek-flash",key,thinking:"enabled",effort:"low");
            var c2=new AiConnection("https://other.invalid/v1","other-model","synthetic-other-key");
            string id1=store.SaveProfile(null,"DeepSeek日常",c1,true),id2=store.SaveProfile(null,"另一套服务",c2,true);
            string saved=File.ReadAllText(path);
            check(store.Profiles().Count==2 && !saved.Contains(key) && !saved.Contains(c2.KeyForUi()) && store.ActiveId==id2,"multiple named API profiles persist encrypted credentials and selected identity");
            try{store.SaveProfile(null,"DeepSeek日常",c2,false);throw new Exception("duplicate profile name accepted");}catch(ArgumentException){check(File.ReadAllText(path)==saved,"ambiguous duplicate API profile name rejected without changing saved destinations");}
            var modified=JsonNode.Parse(saved)!;modified["Profiles"]![1]!["ProtectedKey"]="invalid ciphertext";File.WriteAllText(path,modified.ToJsonString());
            check(store.Load(id1)?.KeyForUi()==key && store.Load(id1)?.Effort=="low","loading one profile does not decrypt another profile's corrupted credential");
            File.WriteAllText(path,saved);store.Select(id1);
            check(store.Load()?.Model==c1.Model && store.Load()?.KeyForUi()==key && store.Load(id2)?.KeyForUi()==c2.KeyForUi(),"explicit switching restores each model and key independently");
            store.SaveProfile(id1,"DeepSeek改名",c1,false);
            check(store.Load(id1)?.KeyForUi()=="" && store.Load(id2)?.KeyForUi()==c2.KeyForUi(),"opt-out removes only current saved key, preserving another profile");
            store.Delete(id1);check(store.Profiles().Count==1 && store.ActiveId==id2 && store.Load()?.Model==c2.Model,"deleting one API profile preserves the other and coherent active ID");
            var original=JsonNode.Parse(saved)!;string cipher=original["Profiles"]![0]!["ProtectedKey"]!.GetValue<string>();
            string legacy=JsonSerializer.Serialize(new{Version=1,Endpoint=c1.Endpoint,Model=c1.Model,Streaming=false,ProtectedKey=cipher,WebSearch=false});File.WriteAllText(path,legacy);
            check(store.Load()?.KeyForUi()==key && File.ReadAllText(path)==legacy,"legacy single-profile load decrypts without rewriting configuration");
            store.Select("legacy");var backups=Directory.GetFiles(Path.GetDirectoryName(path)!,"*.bak");
            check(backups.Length==1 && File.ReadAllText(backups[0])==legacy && store.Profiles().Count==1 && store.Load()?.KeyForUi()==key,"first explicit legacy mutation backs up exact encrypted v1 before atomic v2 migration");
            store.SaveProfile(null,"新服务",c2,false);check(store.Profiles().Count==2 && store.Load("legacy")?.KeyForUi()==key,"adding another API preserves legacy profile and its destination-bound credential");
            string migrated=File.ReadAllText(path);File.WriteAllText(path,migrated.Replace("\"Version\":2","\"Version\":99"));string future=File.ReadAllText(path);
            try{store.SaveProfile(null,"should not overwrite",c2,false);throw new Exception("future format overwritten");}catch(InvalidDataException){check(File.ReadAllText(path)==future,"unsupported future schema is not overwritten on save");}
        }
        finally{if(Directory.Exists(Path.GetDirectoryName(path)))Directory.Delete(Path.GetDirectoryName(path)!,true);}
    }
}
