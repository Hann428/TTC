using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CheatL.Assistant;

public sealed record GameProfile(string ChineseName="",string EnglishName="",string Version="",string BuildId="",string FileVersion="",string Engine="待识别",string Gameplay="",string Source="未连接游戏",string AppId="",string LocalName="")
{
    public string Name=>ChineseName.Length+EnglishName.Length>0?string.Join(" / ",new[]{ChineseName,EnglishName}.Where(x=>x.Length>0).Distinct()):LocalName;
    public string Summary=>Name.Length>0?Name:"游戏名待确认";
    public string Reference=>$"中文名：{Known(ChineseName)}\n英文名：{Known(EnglishName)}\n本机清单名称（语言未确认）：{Known(LocalName)}\n游戏版本：{Known(Version)}\nSteam BuildID：{Known(BuildId)}\n文件产品版本（非游戏版本保证）：{Known(FileVersion)}\n引擎：{Engine}\n主要玩法：{Known(Gameplay)}\n来源：{Source}\nSteam AppID：{Known(AppId)}";
    static string Known(string value)=>value.Length==0?"待确认":value;
    public GameProfile Confirm(string chinese,string english,string version,string gameplay)=>this with{ChineseName=Clean(chinese,160),EnglishName=Clean(english,160),Version=Clean(version,100),Gameplay=Clean(gameplay,600),Source=Source.Split("；名称/游戏版本/玩法由用户本次确认")[0]+"；名称/游戏版本/玩法由用户本次确认"};
    internal static string Clean(string? text,int max)=>new((text??"").Trim().Where(c=>!char.IsControl(c)).Take(max).ToArray());
}

public static class GameProfiles
{
    // Inspect only manifests alongside the connected executable's own common directory.
    public static GameProfile Inspect(string executable)
    {
        var result=new GameProfile(Source:"已连接进程；游戏名及玩法待确认");
        try{result=result with{FileVersion=GameProfile.Clean(FileVersionInfo.GetVersionInfo(executable).ProductVersion,100)};}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception){}
        var current=Directory.GetParent(Path.GetFullPath(executable));
        for(int depth=0;current?.Parent!=null && depth<10;depth++,current=current.Parent)
        {
            if(!current.Parent.Name.Equals("common",StringComparison.OrdinalIgnoreCase) || current.Parent.Parent is not {} apps || !apps.Name.Equals("steamapps",StringComparison.OrdinalIgnoreCase))continue;
            var matches=new List<GameProfile>();
            try
            {
                int count=0;long bytes=0;var watch=Stopwatch.StartNew();
                foreach(string path in Directory.EnumerateFiles(apps.FullName,"appmanifest_*.acf",SearchOption.TopDirectoryOnly))
                {
                    if(++count>2048 || watch.Elapsed>TimeSpan.FromSeconds(2))return result with{Source="本机清单匹配达到数量/时间预算，身份待确认"};
                    long size=new FileInfo(path).Length;if(size>262144)continue;
                    if((bytes+=size)>8388608)return result with{Source="本机清单读取达到8MiB预算，身份待确认"};
                    using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite);
                    if(input.Length!=size)continue;
                    byte[] data=new byte[(int)size];input.ReadExactly(data);
                    var parsed=FromManifest(System.Text.Encoding.UTF8.GetString(data),current.Name,Path.GetFileNameWithoutExtension(path)[12..]);
                    if(parsed!=null)matches.Add(parsed with{FileVersion=result.FileVersion});
                }
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return result with{Source="本机Steam清单不可读取；身份待确认"};}
            return matches.Count==1?matches[0]:result with{Source=matches.Count>1?"本机清单匹配不唯一，未选择游戏":"未匹配当前安装目录的Steam清单"};
        }
        return result;
    }
    public static GameProfile? FromManifest(string text,string installDirectory,string fileAppId)
    {
        if(text.Length>262144 || !Regex.IsMatch(fileAppId,"^[0-9]{1,12}$"))return null;
        // Valve KeyValues: read the AppState object's direct scalar keys, never nested user data.
        MatchCollection tokens;
        try { tokens=Regex.Matches(text,"\"(?:\\\\.|[^\"\\\\])*\"|[{}]",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1)); }
        catch(RegexMatchTimeoutException){return null;}
        int depth=0;string? key=null;bool app=false;var values=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(Match token in tokens)
        {
            string value=token.Value;
            if(value=="{"){if(depth==0){app=key=="AppState";if(!app)return null;}depth++;key=null;continue;}
            if(value=="}"){if(--depth<0)return null;key=null;continue;}
            value=value[1..^1].Replace("\\\"","\"").Replace("\\\\","\\");
            if(depth>1)continue;
            if(key==null){key=value;continue;}
            if(depth==1 && !values.TryAdd(key,value))return null;
            key=null;
        }
        if(!app || depth!=0 || !values.TryGetValue("installdir",out var dir) || !dir.Equals(installDirectory,StringComparison.OrdinalIgnoreCase)
            || !values.TryGetValue("appid",out var id) || id!=fileAppId)return null;
        string name=GameProfile.Clean(values.GetValueOrDefault("name"),160);
        return new(BuildId:GameProfile.Clean(values.GetValueOrDefault("buildid"),100),Source:"本机Steam清单与当前进程安装目录匹配；清单名的语言尚未确认",AppId:id,LocalName:name);
    }
    // Explicit user action. No path, account identifier, credentials or game memory is sent.
    public static async Task<GameProfile> MatchSteamAsync(GameProfile profile,CancellationToken token,HttpMessageHandler? handler=null)
    {
        if(!Regex.IsMatch(profile.AppId,"^[0-9]{1,12}$"))throw new ArgumentException("请先连接能匹配Steam AppID的游戏；其它游戏可手工补充资料。");
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(token);cancel.CancelAfter(TimeSpan.FromSeconds(15));
        using var http=new HttpClient(new ResponseLimitHandler(handler??new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false}));
        var names=new List<string>();string gameplay="";
        foreach(string lang in new[]{"schinese","english"})
        {
            using var response=await http.GetAsync($"https://store.steampowered.com/api/appdetails?appids={profile.AppId}&l={lang}",HttpCompletionOption.ResponseHeadersRead,cancel.Token);
            response.EnsureSuccessStatusCode();using var stream=await response.Content.ReadAsStreamAsync(cancel.Token);using var json=await JsonDocument.ParseAsync(stream,new JsonDocumentOptions{MaxDepth=16},cancel.Token);
            if(json.RootElement.ValueKind!=JsonValueKind.Object || !json.RootElement.TryGetProperty(profile.AppId,out var entry) || entry.ValueKind!=JsonValueKind.Object
                || !entry.TryGetProperty("success",out var okEl) || okEl.ValueKind!=JsonValueKind.True)
                throw new InvalidDataException("Steam未返回可用资料。");
            if(!entry.TryGetProperty("data",out var data) || data.ValueKind!=JsonValueKind.Object
                || !data.TryGetProperty("steam_appid",out var appEl) || appEl.ToString()!=profile.AppId
                || !data.TryGetProperty("type",out var typeEl) || typeEl.ValueKind!=JsonValueKind.String || typeEl.GetString()!="game"
                || !data.TryGetProperty("name",out var nameEl) || nameEl.ValueKind!=JsonValueKind.String)
                throw new InvalidDataException("Steam资料身份或类型不匹配。");
            names.Add(GameProfile.Clean(nameEl.GetString(),160));
            if(lang=="schinese" && data.TryGetProperty("genres",out var genres) && genres.ValueKind==JsonValueKind.Array)
                gameplay=string.Join(" / ",genres.EnumerateArray().Take(8)
                    .Where(x=>x.ValueKind==JsonValueKind.Object && x.TryGetProperty("description",out var d) && d.ValueKind==JsonValueKind.String)
                    .Select(x=>GameProfile.Clean(x.GetProperty("description").GetString(),60)));
        }
        token.ThrowIfCancellationRequested();return profile with{ChineseName=names[0],EnglishName=names[1],Gameplay=gameplay.Length>0?"Steam类型标签（玩法线索）："+gameplay:profile.Gameplay,Source=profile.Source.Split("；Steam商店中/英文资料")[0]+"；Steam商店中/英文资料，类型标签仅作玩法线索；"+DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm")};
    }
}

public static class GuideSearch
{
    public static Uri Build(string provider,GameProfile profile,string question)
    {
        if(profile.Name.Length==0)throw new ArgumentException("先连接并确认游戏名，或在游戏资料中补充名称。");
        if(string.IsNullOrWhiteSpace(question) || question.Length>2000)throw new ArgumentException("请填写攻略问题（最多2000字符）。");
        string query=profile.Name+" "+(profile.Version.Length>0?profile.Version+" ":"")+question.Trim();
        string prefix=provider switch{"baidu"=>"https://www.baidu.com/s?wd=","google"=>"https://www.google.com/search?q=","bing"=>"https://www.bing.com/search?q=","douyin"=>"https://www.douyin.com/search/","bilibili"=>"https://search.bilibili.com/all?keyword=","youtube"=>"https://www.youtube.com/results?search_query=",_=>throw new ArgumentException("未知搜索入口。")};
        return new(prefix+Uri.EscapeDataString(query));
    }
    public static bool SafeLink(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 4096 || text.Any(char.IsControl))
            return false;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0)
            return false;
        if (uri.IsLoopback || AiConnection.IsStrictLoopback(uri))
            return false;
        if (System.Net.IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var ip))
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (System.Net.IPAddress.IsLoopback(ip) || ip.Equals(System.Net.IPAddress.Any) || ip.Equals(System.Net.IPAddress.IPv6Any) || ip.IsIPv6LinkLocal)
                return false;
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                byte[] b = ip.GetAddressBytes();
                if (b[0] == 127 || b[0] == 0 || (b[0] == 169 && b[1] == 254))
                    return false;
            }
        }
        return true;
    }
}
