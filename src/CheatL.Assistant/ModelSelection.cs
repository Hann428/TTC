using System.Net.Http.Headers;
using System.Text.Json;
using OpenAI.Chat;

namespace CheatL.Assistant;

public sealed record AiModel(string Id,string Name,IReadOnlyList<string> Efforts,string DefaultEffort,bool SupportsStructuredOutputs=false,bool MandatoryReasoning=false);
public sealed record AiModelCatalog(IReadOnlyList<AiModel> Models,int TotalDeclared,bool Truncated,bool AutoV1Fallback=false);

public static class ModelSelection
{
    public const long CatalogByteLimit = 16L * 1024 * 1024;
    public const int MaxCatalogModels = 4096;

    public static bool IsDeepSeek(AiConnection connection)=>connection.ParameterProtocol=="deepseek" || connection.ParameterProtocol=="auto" && Uri.TryCreate(VendorProtocolAdapters.UnpinEndpoint(connection.Endpoint),UriKind.Absolute,out var uri) && uri.Host.Equals("api.deepseek.com",StringComparison.OrdinalIgnoreCase);
    public static bool SupportsReasoningEffort(AiConnection connection)=>VendorProtocolAdapters.ResolveProtocol(connection) is AiWireProtocol.DeepSeek or AiWireProtocol.OpenAiEffort or AiWireProtocol.OpenRouter or AiWireProtocol.Anthropic or AiWireProtocol.Gemini or AiWireProtocol.AzureOpenAi || (connection.ParameterProtocol=="auto" && VendorProtocolAdapters.IsSiliconFlowHost(connection.Endpoint));
    public static string Description(AiConnection c)=>$"请求模型：{c.Model}；协议：{VendorProtocolAdapters.ProtocolDisplayName(VendorProtocolAdapters.ResolveProtocol(c))}；思考：{(c.Thinking switch{"enabled"=>"开启","disabled"=>"关闭",_=>"服务默认"})}；推理档位：{(c.Thinking=="disabled"?"不适用":c.Effort switch{"low"=>"低","high"=>"高","max"=>"最高",_=>"服务默认"})}";
    public static void Validate(AiConnection c)
    {
        if(c.ParameterProtocol is not ("auto" or "generic" or "deepseek" or "openai_effort" or "openrouter" or "anthropic" or "gemini" or "azure") || c.Thinking is not ("default" or "enabled" or "disabled") || c.Effort is not ("default" or "low" or "high" or "max"))throw new ArgumentException("模型参数选项不支持。");
        if(!SupportsReasoningEffort(c) && (c.Thinking!="default" || c.Effort!="default"))throw new ArgumentException("此服务尚未确认思考参数协议；请使用服务默认，或明确选择兼容参数协议。");
        if(c.Thinking!="enabled" && c.Effort!="default")throw new ArgumentException("只有明确开启思考时才设置推理档位。");
    }
    public static ChatCompletionOptions ChatOptions(AiConnection c)
    {
        Validate(c);var options=new ChatCompletionOptions();
        var proto = VendorProtocolAdapters.ResolveProtocol(c);
        if(IsDeepSeek(c))
        {
            // OpenAI 2.14.0 is pinned; transport tests cover these vendor-specific fields on upgrades.
#pragma warning disable SCME0001
            if(c.Thinking!="default")options.Patch.Set("$.thinking"u8,BinaryData.FromObjectAsJson(new{type=c.Thinking}));
            if(c.Effort!="default")options.Patch.Set("$.reasoning_effort"u8,c.Effort);
#pragma warning restore SCME0001
        }
        else if(proto==AiWireProtocol.OpenRouter)
        {
#pragma warning disable SCME0001
            if(c.Thinking=="disabled")
                options.Patch.Set("$.reasoning"u8,BinaryData.FromObjectAsJson(new{effort="none"}));
            else if(c.Thinking=="enabled")
                options.Patch.Set("$.reasoning"u8,BinaryData.FromObjectAsJson(new{effort=c.Effort!="default"?c.Effort:"high"}));
#pragma warning restore SCME0001
        }
        else if(c.ParameterProtocol=="auto" && VendorProtocolAdapters.IsSiliconFlowHost(c.Endpoint))
        {
#pragma warning disable SCME0001
            if(c.Thinking!="default")
                options.Patch.Set("$.enable_thinking"u8,c.Thinking=="enabled");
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
        var protocol=VendorProtocolAdapters.ResolveProtocol(connection);
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(token);cancel.CancelAfter(TimeSpan.FromSeconds(15));
        if(protocol is AiWireProtocol.Anthropic or AiWireProtocol.Gemini or AiWireProtocol.AzureOpenAi)
        {
            try
            {
                return await VendorProtocolAdapters.ListNativeModelsAsync(protocol,connection,endpoint,cancel.Token,handler).ConfigureAwait(false);
            }
            catch(OperationCanceledException) when(!token.IsCancellationRequested){throw new AiFailure("AI-MODELS-TIMEOUT","模型列表读取超过15秒，可手动重试或手填模型。");}
            catch(Exception ex) when(ex is HttpRequestException or IOException){throw new AiFailure("AI-MODELS-NETWORK","模型列表连接失败，请核对网络和证书；可继续手填模型。");}
            catch(JsonException){throw new AiFailure("AI-MODELS-PROTOCOL","模型列表格式不支持；可继续手填模型。");}
        }
        using var http=new HttpClient(new ResponseLimitHandler(handler??new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false,UseProxy=!AiConnection.IsLoopbackOrPrivateLan(endpoint)}, maxBytes: CatalogByteLimit)){Timeout=Timeout.InfiniteTimeSpan};
        Uri modelsUri = new(endpoint,"models");
        bool autoV1Fallback = false;
        try
        {
            HttpResponseMessage response;
            using (var request=new HttpRequestMessage(HttpMethod.Get,modelsUri))
            {
                if(connection.Key.Length>0)request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",connection.Key);
                VendorProtocolAdapters.ApplyOpenRouterAppHeaders(request, modelsUri);
                response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,cancel.Token);
            }
            if(response.StatusCode==System.Net.HttpStatusCode.NotFound && !VendorProtocolAdapters.IsExactPinnedEndpoint(connection.Endpoint)
                && VendorProtocolAdapters.TryBuildV1FallbackUri(modelsUri, out var v1ModelsUri))
            {
                response.Dispose();
                using var retryReq=new HttpRequestMessage(HttpMethod.Get,v1ModelsUri);
                if(connection.Key.Length>0)retryReq.Headers.Authorization=new AuthenticationHeaderValue("Bearer",connection.Key);
                VendorProtocolAdapters.ApplyOpenRouterAppHeaders(retryReq, v1ModelsUri);
                response=await http.SendAsync(retryReq,HttpCompletionOption.ResponseHeadersRead,cancel.Token);
                if(response.IsSuccessStatusCode) autoV1Fallback = true;
            }
            using (response)
            {
                if(!response.IsSuccessStatusCode)
                {
                    string errBody = await VendorProtocolAdapters.SafeReadShortErrorAsync(response, cancel.Token).ConfigureAwait(false);
                    throw new AiFailure("AI-MODELS-HTTP-"+(int)response.StatusCode,
                        VendorProtocolAdapters.ClassifySafeHttpFailure((int)response.StatusCode, errBody) + "（仍可继续手填模型。）");
                }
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
                    bool structuredOutputs=false, mandatoryReasoning=false;
                    if(item.TryGetProperty("effort",out var effort) && effort.ValueKind==JsonValueKind.Object)
                    {
                        if(effort.TryGetProperty("supported_levels",out var supported) && supported.ValueKind==JsonValueKind.Array)
                            levels.AddRange(supported.EnumerateArray().Where(x=>x.ValueKind==JsonValueKind.String).Select(x=>x.GetString()!).Where(x=>x is "low" or "high" or "max").Distinct());
                        if(effort.TryGetProperty("default_level",out var def) && def.ValueKind==JsonValueKind.String && levels.Contains(def.GetString()!))defaultLevel=def.GetString()!;
                    }
                    // OpenRouter /models metadata: reasoning { supported_efforts, default_effort, mandatory } + supported_parameters.
                    if(item.TryGetProperty("reasoning",out var reasoningObj) && reasoningObj.ValueKind==JsonValueKind.Object)
                    {
                        if(reasoningObj.TryGetProperty("supported_efforts",out var se) && se.ValueKind==JsonValueKind.Array)
                            foreach(var x in se.EnumerateArray())
                                if(x.ValueKind==JsonValueKind.String && x.GetString() is ("low" or "high" or "max") and var lv && !levels.Contains(lv))
                                    levels.Add(lv);
                        if(defaultLevel.Length==0 && reasoningObj.TryGetProperty("default_effort",out var de) && de.ValueKind==JsonValueKind.String && levels.Contains(de.GetString()!))
                            defaultLevel=de.GetString()!;
                        if(reasoningObj.TryGetProperty("mandatory",out var mand) && mand.ValueKind==JsonValueKind.True)
                            mandatoryReasoning=true;
                    }
                    if(item.TryGetProperty("supported_parameters",out var sp) && sp.ValueKind==JsonValueKind.Array)
                    {
                        foreach(var p in sp.EnumerateArray())
                            if(p.ValueKind==JsonValueKind.String && p.GetString() is "structured_outputs")
                                structuredOutputs=true;
                    }
                    models.Add(new(value,name,levels,defaultLevel,structuredOutputs,mandatoryReasoning));
                }
                token.ThrowIfCancellationRequested();return new(models,totalDeclared,truncated,autoV1Fallback);
            }
        }
        catch(OperationCanceledException) when(!token.IsCancellationRequested){throw new AiFailure("AI-MODELS-TIMEOUT","模型列表读取超过15秒，可手动重试或手填模型。");}
        catch(Exception ex) when(ex is HttpRequestException or IOException){throw new AiFailure("AI-MODELS-NETWORK","模型列表连接失败，请核对网络和证书；可继续手填模型。");}
        catch(JsonException){throw new AiFailure("AI-MODELS-PROTOCOL","模型列表格式不支持；可继续手填模型。");}
    }

    static readonly (string Token, int Bonus)[] FlagshipChatTokens =
    [
        ("deepseek-v4-pro", 126), ("deepseek-v4.1-flash", 124), ("deepseek-flash", 122), ("deepseek-reasoner", 118), ("deepseek-r1", 116), ("deepseek-chat", 112), ("deepseek-v3", 110),
        ("gpt-6.3", 126), ("gpt-6.2", 124), ("gpt-6-luna", 120), ("gpt-6", 118), ("gpt-5", 114), ("gpt-4.1", 108), ("gpt-4o", 106), ("o4-mini", 106), ("o3", 104),
        ("claude-opus-4", 124), ("claude-sonnet-4", 122), ("claude-3.7", 110), ("claude-3-7", 110), ("claude-3.5-sonnet", 104),
        ("gemini-4", 124), ("gemini-3.8", 120), ("gemini-3.5", 116), ("gemini-2.5-pro", 110), ("gemini-2.5-flash", 106),
        ("grok-5", 124), ("grok-4.7", 122), ("grok-4.3", 118), ("grok-4", 114), ("grok-3", 104),
        ("qwen4", 122), ("qwen3.8", 118), ("qwen3.5", 114), ("qwen3", 110), ("qwen-max", 106), ("qwen-plus", 104), ("qwen2.5", 100),
        ("kimi-k3", 120), ("glm-5", 120), ("glm-4.7", 114), ("glm-4", 104),
        ("doubao-seed-evolving", 120), ("doubao-seed-2", 118), ("doubao", 104),
        ("minimax-m4", 116), ("minimax-m3", 112), ("step-5", 116), ("step-3.7", 112),
        ("hy4-flash", 116), ("hy4", 114), ("mistral-5", 114), ("mistral-small-2603", 110),
        ("gemma-4", 108), ("gpt-oss-120b", 108), ("gpt-oss-20b", 104), ("llama-4", 104), ("mistral-large", 100)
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
