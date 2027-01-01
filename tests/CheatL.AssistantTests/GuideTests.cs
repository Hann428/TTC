using System.Net;
using System.Text;
using System.Text.Json;
using CheatL.Assistant;

static class GuideTests
{
    public static async Task Run(Action<bool,string> check)
    {
        const string manifest="""
        "AppState" { "appid" "1942280" "name" "Brotato" "installdir" "Brotato" "buildid" "12345" "UserConfig" { "name" "not game name" } }
        """;
        var profile=GameProfiles.FromManifest(manifest,"Brotato","1942280")!;
        string testDirectory=Path.Combine(Path.GetTempPath(),"CheatL-ProfileTest-"+Guid.NewGuid().ToString("N"));
        try
        {
            string apps=Path.Combine(testDirectory,"steamapps"),game=Path.Combine(apps,"common","Brotato","bin");Directory.CreateDirectory(game);
            string exe=Path.Combine(game,"game.exe");File.WriteAllText(exe,"synthetic fixture, not executable");File.WriteAllText(Path.Combine(apps,"appmanifest_1942280.acf"),manifest);
            var actual=GameProfiles.Inspect(exe);check(actual.AppId=="1942280" && actual.LocalName=="Brotato","real local file path matches only its own Steam library manifest");
            File.WriteAllText(Path.Combine(apps,"appmanifest_123.acf"),manifest.Replace("1942280","123"));
            check(GameProfiles.Inspect(exe).AppId=="","ambiguous directory match is not silently selected");
        }
        finally{if(Directory.Exists(testDirectory))Directory.Delete(testDirectory,true);}
        check(profile.LocalName=="Brotato" && profile.EnglishName=="" && profile.BuildId=="12345" && profile.Version=="" && profile.ChineseName=="","manifest identity is directory plus AppID; locale and game version never guessed");
        check(GameProfiles.FromManifest(manifest,"Other","1942280")==null && GameProfiles.FromManifest(manifest,"Brotato","1")==null,"same-named process or foreign manifest cannot match another install identity");
        check(GameProfiles.FromManifest(manifest.Replace("\"buildid\"","\"name\""),"Brotato","1942280")==null,"duplicate direct identity keys rejected while nested names ignored");
        profile=profile.Confirm("土豆兄弟","Brotato","1.x","波次战斗 / 商店构筑");
        check(profile.Reference.Contains("1.x") && profile.Reference.Contains("12345") && profile.Source.Contains("用户本次确认"),"manual facts have provenance and keep version fields separate");
        foreach(var provider in new[]{"baidu","google","bing","douyin","bilibili","youtube"})
        {
            var uri=GuideSearch.Build(provider,profile,"帽子 & +10% / 伤害? #");
            check(uri.Scheme=="https" && Uri.UnescapeDataString(uri.AbsoluteUri).Contains("土豆兄弟 / Brotato 1.x 帽子 & +10% / 伤害? #") && uri.Fragment=="","encoded search query preserves Chinese and special characters: "+provider);
        }
        try{GuideSearch.Build("bing",new(),"game?");throw new Exception("missing name accepted");}catch(ArgumentException){check(true,"unknown game requires a confirmed name before browser search");}
        check(!GuideSearch.SafeLink("file:///C:/x") && !GuideSearch.SafeLink("javascript:alert(1)") && !GuideSearch.SafeLink("https://user:password@example.org/"),"source URLs cannot invoke local files, scripts or embedded credentials");
        const string key="synthetic-search-credential";
        var draft=GuideClient.Draft("角色攻略",profile.Reference);
        var connection=new AiConnection("https://example.invalid/v1","search-model",key,false,true);
        string settingsPath=Path.Combine(Path.GetTempPath(),"CheatL-SearchSettings-"+Guid.NewGuid().ToString("N"),"settings.json");
        try{var settings=new AiSettingsStore(settingsPath);settings.Save(connection,false);check(settings.Load()?.WebSearch==true && settings.Load()?.KeyForUi()=="","explicit search protocol persists without saving a credential");}
        finally{if(Directory.Exists(Path.GetDirectoryName(settingsPath)))Directory.Delete(Path.GetDirectoryName(settingsPath)!,true);}
        string response="""{"status":"completed","output":[{"type":"web_search_call","status":"completed"},{"type":"message","content":[{"type":"output_text","text":"参考[1]，先核对版本。","annotations":[{"type":"url_citation","url":"https://example.org/guide","title":"攻略来源"},{"type":"url_citation","url":"javascript:bad()","title":"禁止"},{"type":"url_citation","url":"https://example.org/guide","title":"重复"}]}]}]}""";
        var mock=new Mock(async request=>{
            string body=await request.Content!.ReadAsStringAsync();using var json=JsonDocument.Parse(body);
            check(request.RequestUri!.AbsoluteUri=="https://example.invalid/v1/responses" && request.Headers.Authorization?.Parameter==key && !body.Contains(key),"search uses selected Responses endpoint, key only in auth header");
            check(json.RootElement.GetProperty("tools")[0].GetProperty("type").GetString()=="web_search" && json.RootElement.GetProperty("tool_choice").GetString()=="required" && !json.RootElement.GetProperty("store").GetBoolean(),"only read-only web tool requested without server conversation storage");
            return new(HttpStatusCode.OK){Content=new StringContent(response,Encoding.UTF8,"application/json")};
        });
        var answer=await GuideClient.SearchAsync(connection,draft,default,mock);
        check(answer.Sources.Count==1 && answer.Text.Contains("参考") && mock.Calls==1,"completed web call and safe citations required; links deduplicated");
        foreach(string bad in new[]{response.Replace("\"web_search_call\"","\"other_tool\""),response.Replace("url_citation","other_annotation"),response.Replace("\"status\":\"completed\",\"output\"","\"status\":\"incomplete\",\"output\"")})
        {
            try{using var json=JsonDocument.Parse(bad);GuideClient.Parse(json.RootElement);throw new Exception("unverified search accepted");}catch(AiFailure){check(true,"missing search evidence/citation or incomplete response cannot claim successful retrieval");}
        }
        mock=new Mock(_=>throw new Exception("must not send"));
        try{await GuideClient.SearchAsync(new(connection.Endpoint,connection.Model,key),draft,default,mock);throw new Exception("unconfigured protocol sent");}catch(AiFailure){check(mock.Calls==0,"generic chat endpoint never silently implies search support");}
        mock=new Mock(_=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest){Content=new StringContent(key)}));
        try{await GuideClient.SearchAsync(connection,draft,default,mock);throw new Exception("unsupported search accepted");}catch(AiFailure ex){check(!ex.Message.Contains(key) && mock.Calls==1,"unsupported protocol classified without raw service error or silent fallback");}
        using(var cancel=new CancellationTokenSource())
        {
            mock=new Mock(_=>{cancel.Cancel();return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(response)});});
            try{await GuideClient.SearchAsync(connection,draft,cancel.Token,mock);throw new Exception("late search accepted");}catch(OperationCanceledException){check(true,"canceled search cannot return late citations");}
        }
        int requests=0;
        mock=new Mock(request=>{
            requests++;check(request.Headers.Authorization==null && request.RequestUri!.Host=="store.steampowered.com" && !request.RequestUri.Query.Contains("Cheat"),"Steam metadata request sends no credentials or local path");
            string name=request.RequestUri!.Query.Contains("schinese")?"土豆兄弟":"Brotato";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(new Dictionary<string,object>{[profile.AppId]=new{success=true,data=new{steam_appid=1942280,type="game",name,genres=new[]{new{description="动作"}}}}}))});
        });
        var matched=await GameProfiles.MatchSteamAsync(profile,default,mock);
        check(requests==2 && matched.ChineseName=="土豆兄弟" && matched.EnglishName=="Brotato" && matched.Version==profile.Version && matched.Gameplay.Contains("线索") && matched.Source.StartsWith(profile.Source),"Steam locales match AppID while preserving prior identity evidence; genres remain clues and never overwrite game version");
    }
}
