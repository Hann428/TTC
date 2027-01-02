using System.Net.Http.Headers;
using System.Text.Json;
using OpenAI.Chat;

namespace CheatL.Assistant;

public sealed record AiModel(string Id,string Name,IReadOnlyList<string> Efforts,string DefaultEffort);
public sealed record AiModelCatalog(IReadOnlyList<AiModel> Models,int TotalDeclared,bool Truncated);

public static class ModelSelection
{
    public const long CatalogByteLimit = 16L * 1024 * 1024;
    public const int MaxCatalogModels = 4096;

    public static bool IsDeepSeek(AiConnection connection)=>connection.ParameterProtocol=="deepseek" || connection.ParameterProtocol=="auto" && Uri.TryCreate(connection.Endpoint,UriKind.Absolute,out var uri) && uri.Host.Equals("api.deepseek.com",StringComparison.OrdinalIgnoreCase);
    public static bool SupportsReasoningEffort(AiConnection connection)=>IsDeepSeek(connection) || connection.ParameterProtocol=="openai_effort";
    public static string Description(AiConnection c)=>$"请求模型：{c.Model}；思考：{(c.Thinking switch{"enabled"=>"开启","disabled"=>"关闭",_=>"服务默认"})}；推理档位：{(c.Thinking=="disabled"?"不适用":c.Effort switch{"low"=>"低","high"=>"高","max"=>"最高",_=>"服务默认"})}";
    public static void Validate(AiConnection c)
    {
        if(c.ParameterProtocol is not ("auto" or "generic" or "deepseek" or "openai_effort") || c.Thinking is not ("default" or "enabled" or "disabled") || c.Effort is not ("default" or "low" or "high" or "max"))throw new ArgumentException("模型参数选项不支持。");
        if(!SupportsReasoningEffort(c) && (c.Thinking!="default" || c.Effort!="default"))throw new ArgumentException("此服务尚未确认思考参数协议；请使用服务默认，或明确选择兼容参数协议。");
        if(c.Thinking!="enabled" && c.Effort!="default")throw new ArgumentException("只有明确开启思考时才设置推理档位。");
    }
    public static ChatCompletionOptions ChatOptions(AiConnection c)
    {
        Validate(c);var options=new ChatCompletionOptions();
        if(IsDeepSeek(c))
        {
            // OpenAI 2.14.0 is pinned; transport tests cover these vendor-specific fields on upgrades.
#pragma warning disable SCME0001
            if(c.Thinking!="default")options.Patch.Set("$.thinking"u8,BinaryData.FromObjectAsJson(new{type=c.Thinking}));
            if(c.Effort!="default")options.Patch.Set("$.reasoning_effort"u8,c.Effort);
#pragma warning restore SCME0001
        }
        else if(c.ParameterProtocol=="openai_effort" && c.Thinking=="enabled" && c.Effort!="default")
        {
#pragma warning disable SCME0001
            options.Patch.Set("$.reasoning_effort"u8,c.Effort);
#pragma warning restore SCME0001
        }
        return options;
    }
    public static string? ResponseEffort(AiConnection c)
    {
        Validate(c);
        if(SupportsReasoningEffort(c) && c.Thinking=="enabled" && c.Effort=="default")throw new ArgumentException("联网协议开启思考时，请明确选择低、高或最高档位。");
        return SupportsReasoningEffort(c)?c.Thinking=="disabled"?"none":c.Effort!="default"?c.Effort:null:null;
    }
    public static string CleanReported(string? value,string key)
    {
        string text=value??"";
        if(key.Length>0)text=text.Replace(key,"[密钥已隐藏]",StringComparison.Ordinal);
        return GameProfile.Clean(text,200);
    }
    // A model catalog is a service declaration, not independent proof of the weights behind an alias.
    public static async Task<IReadOnlyList<AiModel>> ListAsync(AiConnection connection,CancellationToken token,HttpMessageHandler? handler=null)
        => (await ListCatalogAsync(connection,token,handler).ConfigureAwait(false)).Models;

    public static async Task<AiModelCatalog> ListCatalogAsync(AiConnection connection,CancellationToken token,HttpMessageHandler? handler=null)
    {
        var endpoint=connection.Validate(requireModel:false);
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(token);cancel.CancelAfter(TimeSpan.FromSeconds(15));
        using var http=new HttpClient(new ResponseLimitHandler(handler??new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false,UseProxy=!AiConnection.IsLoopbackOrPrivateLan(endpoint)}, maxBytes: CatalogByteLimit)){Timeout=Timeout.InfiniteTimeSpan};
        using var request=new HttpRequestMessage(HttpMethod.Get,new Uri(endpoint,"models"));
        if(connection.Key.Length>0)request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",connection.Key);
        try
        {
            using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,cancel.Token);
            if(!response.IsSuccessStatusCode)throw new AiFailure("AI-MODELS-HTTP-"+(int)response.StatusCode,"模型列表读取失败；请核对服务地址、密钥及/models支持情况，可继续手填模型。没有自动重试或切换服务。");
            using var stream=await response.Content.ReadAsStreamAsync(cancel.Token);using var json=await JsonDocument.ParseAsync(stream,new JsonDocumentOptions{MaxDepth=16},cancel.Token);
            if(json.RootElement.ValueKind!=JsonValueKind.Object || !AssistantProtocol.Unique(json.RootElement) || !json.RootElement.TryGetProperty("data",out var data) || data.ValueKind!=JsonValueKind.Array)throw new AiFailure("AI-MODELS-PROTOCOL","服务未返回可识别的模型列表，可继续手填模型。");
            var models=new List<AiModel>();
            var seenIds=new HashSet<string>(StringComparer.Ordinal);
            int totalDeclared=0;
            bool truncated=false;
            foreach(var item in data.EnumerateArray())
            {
                totalDeclared++;
                if(models.Count>=MaxCatalogModels){truncated=true;continue;}
                if(item.ValueKind!=JsonValueKind.Object || !item.TryGetProperty("id",out var id) || id.ValueKind!=JsonValueKind.String)continue;
                string value=CleanReported(id.GetString(),connection.Key);if(value.Length is 0 or >160 || !seenIds.Add(value))continue;
                string name=CleanReported(item.TryGetProperty("name",out var label) && label.ValueKind==JsonValueKind.String?label.GetString():null,connection.Key);
                var levels=new List<string>();string defaultLevel="";
                if(item.TryGetProperty("effort",out var effort) && effort.ValueKind==JsonValueKind.Object)
                {
                    if(effort.TryGetProperty("supported_levels",out var supported) && supported.ValueKind==JsonValueKind.Array)
                        levels.AddRange(supported.EnumerateArray().Where(x=>x.ValueKind==JsonValueKind.String).Select(x=>x.GetString()!).Where(x=>x is "low" or "high" or "max").Distinct());
                    if(effort.TryGetProperty("default_level",out var def) && def.ValueKind==JsonValueKind.String && levels.Contains(def.GetString()!))defaultLevel=def.GetString()!;
                }
                models.Add(new(value,name,levels,defaultLevel));
            }
            token.ThrowIfCancellationRequested();return new(models,totalDeclared,truncated);
        }
        catch(OperationCanceledException) when(!token.IsCancellationRequested){throw new AiFailure("AI-MODELS-TIMEOUT","模型列表读取超过15秒，可手动重试或手填模型。");}
        catch(Exception ex) when(ex is HttpRequestException or IOException){throw new AiFailure("AI-MODELS-NETWORK","模型列表连接失败，请核对网络和证书；可继续手填模型。");}
        catch(JsonException){throw new AiFailure("AI-MODELS-PROTOCOL","模型列表格式不支持；可继续手填模型。");}
    }

    static readonly (string Token, int Bonus)[] FlagshipChatTokens =
    [
        ("deepseek-reasoner", 120), ("deepseek-r1", 118), ("deepseek-chat", 116), ("deepseek-v3", 114),
        ("gpt-5", 118), ("gpt-4.1", 112), ("gpt-4o", 110), ("o4-mini", 108), ("o3", 106),
        ("claude-opus-4", 116), ("claude-sonnet-4", 115), ("claude-3.7", 110), ("claude-3-7", 110), ("claude-3.5-sonnet", 106), ("claude-3-5-sonnet", 106),
        ("gemini-2.5-pro", 114), ("gemini-2.5-flash", 112), ("gemini-2.0-flash", 102),
        ("grok-4", 114), ("grok-3", 108),
        ("qwen3", 112), ("qwen-max", 108), ("qwen-plus", 106), ("qwen2.5", 102),
        ("glm-4", 104), ("doubao", 104), ("kimi", 104), ("moonshot", 100),
        ("llama-4", 98), ("llama-3.3", 94), ("mistral-large", 92)
    ];

    static readonly string[] NonChatUtilityTokens =
    [
        "embedding", "embed", "whisper", "tts", "speech", "audio", "transcribe",
        "dall-e", "imagen", "flux", "moderation", "rerank", "bge-", "realtime", "deprecated", "legacy"
    ];

    /// <summary>Sorts fetched API models intelligently: current selection first, flagship chat/reasoning models next, non-chat utility models last.</summary>
    public static IReadOnlyList<AiModel> SortSmart(IReadOnlyList<AiModel> models, string? currentModelId = null)
    {
        if (models.Count <= 1) return models;
        string current = (currentModelId ?? "").Trim();
        return models
            .Select((m, idx) => (Model: m, Index: idx, Score: ScoreModel(m.Id, current)))
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Index)
            .Select(x => x.Model)
            .ToArray();
    }

    static int ScoreModel(string id, string currentModelId)
    {
        if (currentModelId.Length > 0 && id.Equals(currentModelId, StringComparison.OrdinalIgnoreCase))
            return 10_000;

        string lower = id.ToLowerInvariant();
        foreach (string util in NonChatUtilityTokens)
            if (lower.Contains(util, StringComparison.Ordinal))
                return -500;

        int score = 0;
        foreach (var (token, bonus) in FlagshipChatTokens)
        {
            if (lower.Contains(token, StringComparison.Ordinal) && bonus > score)
                score = bonus;
        }
        if (lower.EndsWith(":free", StringComparison.Ordinal)) score += 6;
        if (lower.Contains("instruct", StringComparison.Ordinal) || lower.Contains("chat", StringComparison.Ordinal)) score += 4;
        if (lower.Contains("preview", StringComparison.Ordinal) || lower.Contains("exp", StringComparison.Ordinal)) score -= 3;
        return score;
    }
}
