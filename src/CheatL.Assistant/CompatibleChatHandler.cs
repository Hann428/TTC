using System.Net;
using System.Text;
using System.Text.Json;

namespace CheatL.Assistant;

// The inner handler bounds the original
// response, including streams without Content-Length. Never retry a partially read stream.
internal sealed class CompatibleChatHandler(HttpMessageHandler inner, bool streaming, ToolResponse tools, bool retry, Uri? exactPinnedUri = null) : DelegatingHandler(inner)
{
    internal static TimeSpan? RetryDelay(HttpResponseMessage response, int attempt)
    {
        if (attempt is < 0 or >= 2 || (int)response.StatusCode is not (429 or 500 or 502 or 503 or 504)) return null;
        var hint = response.Headers.RetryAfter;
        if (hint == null && response.Headers.Contains("Retry-After")) return null;
        var wait = hint?.Delta ?? (hint?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.Zero;
        if (wait > TimeSpan.FromSeconds(5)) return null;
        var floor = TimeSpan.FromMilliseconds(200 << attempt);
        return wait < floor ? floor : wait;
    }

    static HttpRequestMessage Copy(HttpRequestMessage source,byte[] bytes,Uri? targetUri=null)
    {
        var request = new HttpRequestMessage(source.Method,targetUri ?? source.RequestUri)
        {
            Version=source.Version, VersionPolicy=source.VersionPolicy, Content=new ByteArrayContent(bytes)
        };
        foreach (var header in source.Headers) request.Headers.TryAddWithoutValidation(header.Key,header.Value);
        if (source.Content != null)
            foreach (var header in source.Content.Headers)
                request.Content.Headers.TryAddWithoutValidation(header.Key,header.Value);
        return request;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        byte[] originalBody = request.Content == null ? [] : await request.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        byte[] body = originalBody;
        Uri? activeUri = exactPinnedUri ?? request.RequestUri;
        bool paramDegraded = false;
        bool v1FallbackTried = false;

        // Cherry Studio reasoningParamFallback: skip doomed 400 round-trip if (origin, model) already required degradation.
        if (VendorProtocolAdapters.ShouldPreDegrade(activeUri, body)
            && VendorProtocolAdapters.TryBuildDegradedOpenAiBody(body, out byte[] preDegraded))
        {
            body = preDegraded;
            paramDegraded = true;
        }

        for (int attempt=0;;attempt++)
        {
            using var next = Copy(request,body,activeUri);
            VendorProtocolAdapters.ApplyOpenRouterAppHeaders(next, activeUri);
            var response = await base.SendAsync(next,token).ConfigureAwait(false);
            if (!v1FallbackTried && exactPinnedUri == null && response.StatusCode == HttpStatusCode.NotFound
                && VendorProtocolAdapters.TryBuildV1FallbackUri(activeUri, out Uri v1Uri))
            {
                response.Dispose();
                activeUri = v1Uri;
                v1FallbackTried = true;
                attempt--;
                continue;
            }
            if (!paramDegraded && (int)response.StatusCode is 400 or 422
                && VendorProtocolAdapters.TryBuildDegradedOpenAiBody(body, out byte[] degradedBody))
            {
                response.Dispose();
                body = degradedBody;
                paramDegraded = true;
                attempt--;
                continue;
            }
            if (retry && RetryDelay(response,attempt) is { } wait)
            {
                response.Dispose();
                await Task.Delay(wait,token).ConfigureAwait(false);
                continue;
            }
            response.RequestMessage=request;
            if (!response.IsSuccessStatusCode) return response;
            if (paramDegraded) VendorProtocolAdapters.RememberDegraded(activeUri, originalBody);
            try
            {
                var original = response.Content;
                if (streaming)
                {
                    var input = await original.ReadAsStreamAsync(token).ConfigureAwait(false);
                    response.Content=new StreamContent(new EventStream(original,input,tools));
                    response.Content.Headers.ContentType=new("text/event-stream");
                }
                else
                {
                    var data = await original.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                    using var document=JsonDocument.Parse(data);
                    var root=document.RootElement;
                    if (!AssistantProtocol.Unique(root)) throw new JsonException();
                    token.ThrowIfCancellationRequested();
                    string text="", model=root.TryGetProperty("model",out var tag) ? tag.GetString() ?? "" : "";
                    string? finish;
                    var vendor=Vendor(root, Encoding.UTF8.GetString(data));
                    if (vendor=="claude")
                    {
                        if (root.GetProperty("role").GetString()!="assistant") throw new JsonException();
                        var result=new StringBuilder();
                        int index=0;
                        foreach (var block in root.GetProperty("content").EnumerateArray())
                        {
                            if (Kind(block)=="text") result.Append(block.GetProperty("text").GetString() ?? throw new JsonException());
                            else if (Kind(block)=="tool_use") tools.ClaudeStart(index,block,false);
                            else if (Kind(block) is not ("thinking" or "redacted_thinking")) throw new JsonException();
                            index++;
                        }
                        text=result.ToString();
                        finish=tools.Finish(Finish(root.GetProperty("stop_reason").GetString()),true);
                    }
                    else if (vendor=="local")
                    {
                        if (!root.GetProperty("done").GetBoolean()) throw new JsonException();
                        text=Message(root.GetProperty("message"),tools,false,true);
                        finish=tools.Finish(LocalFinish(root));
                    }
                    else
                    {
                        var choices=root.GetProperty("choices");
                        if (choices.GetArrayLength()!=1) throw new JsonException();
                        var choice=choices[0];
                        if (choice.TryGetProperty("index",out var idx) && idx.GetInt32()!=0) throw new JsonException();
                        text=Message(choice.GetProperty("message"),tools,false,false);
                        finish=tools.Finish(choice.TryGetProperty("finish_reason",out var why) ? why.GetString() : null);
                    }
                    var message=new {role="assistant",content=text};
                    var normalized=new {id="compatible",@object="chat.completion",created=0,model,
                        choices=new[]{new {index=0,message,finish_reason=finish ?? "stop"}}};
                    response.Content=new StringContent(JsonSerializer.Serialize(normalized),Encoding.UTF8,"application/json");
                    original.Dispose();
                }
                return response;
            }
            catch { response.Dispose(); throw; }
        }
    }

    static string Vendor(JsonElement root, string? rawText = null)
    {
        if (root.TryGetProperty("error",out var error) && error.ValueKind != JsonValueKind.Null)
        {
            if (rawText != null)
                throw new AiFailure("AI-HTTP-200-ERROR", VendorProtocolAdapters.ClassifySafeHttpFailure(500, rawText));
            throw new JsonException();
        }
        bool choices=root.TryGetProperty("choices",out _);
        bool local=root.TryGetProperty("done",out _);
        bool claude=Kind(root)!=null;
        if ((choices?1:0)+(local?1:0)+(claude?1:0)!=1) throw new JsonException();
        return choices ? "openai" : local ? "local" : "claude";
    }

    static string LocalFinish(JsonElement root) =>
        root.TryGetProperty("done_reason",out var reason) ? reason.GetString() switch
        { "stop"=>"stop", "length"=>"length", "tool_calls"=>"tool_calls", _=>throw new JsonException() } : "stop";

    static string Message(JsonElement message,ToolResponse tools,bool streaming,bool local)
    {
        if (message.TryGetProperty("role",out var role) && role.GetString() is not ("assistant" or null))
            throw new JsonException();
        tools.Observe(message,streaming,local);
        if (!message.TryGetProperty("content",out var value) || value.ValueKind==JsonValueKind.Null) return "";
        if (value.ValueKind==JsonValueKind.String) return value.GetString()!;
        var text = new StringBuilder();
        foreach (var block in value.EnumerateArray())
        {
            if (Kind(block) is not ("text" or "output_text")) throw new JsonException();
            text.Append(block.GetProperty("text").GetString() ?? throw new JsonException());
        }
        return text.ToString();
    }

    static string? Kind(JsonElement x) => x.TryGetProperty("type",out var t) ? t.GetString() : null;
    static string Finish(string? reason) => reason switch
    {
        "end_turn" or "stop_sequence" => "stop", "max_tokens" => "length", "tool_use" => "tool_use", _ => throw new JsonException()
    };

    // Assemble SSE events, not network chunks. ReadLineAsync handles split CRLF and UTF-8.
    sealed class EventStream(HttpContent owner,Stream input,ToolResponse tools) : Stream
    {
        readonly StreamReader reader=new(input,new UTF8Encoding(false,true),false,1024,leaveOpen:true);
        ReadOnlyMemory<byte> remainder;
        string model="";
        string? finish;
        bool stopped, started;
        int events;
        readonly HashSet<int> contentBlocks = [];
        string? vendor, responseId;
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position {get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override void Flush() { }
        public override int Read(byte[] buffer,int offset,int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override long Seek(long offset,SeekOrigin origin) => throw new NotSupportedException();
        public override Task<int> ReadAsync(byte[] buffer,int offset,int count,CancellationToken token)
            => ReadAsync(buffer.AsMemory(offset,count),token).AsTask();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { reader.Dispose(); owner.Dispose(); }
            base.Dispose(disposing);
        }

        string? ConvertEvent(string data)
        {
            if (++events > 8192) throw new JsonException();
            if (data=="[DONE]")
            {
                if (vendor!="openai" || tools.HasCalls && finish==null) throw new JsonException();
                stopped=true;
                return data;
            }
            using var doc=JsonDocument.Parse(data);
            var root=doc.RootElement;
            if (!AssistantProtocol.Unique(root)) throw new JsonException();
            string current=Vendor(root, data);
            vendor ??= current;
            if (current!=vendor) throw new JsonException();
            string content="";
            if (vendor is "openai" or "local")
            {
                if (root.TryGetProperty("model",out var tag) && tag.GetString() is { Length: >0 } value)
                {
                    if (model!="" && model!=value) throw new JsonException();
                    model=value;
                }
                if (vendor=="openai")
                {
                    if (root.TryGetProperty("id",out var id))
                    {
                        responseId ??= id.GetString();
                        if (responseId!=id.GetString()) throw new JsonException();
                    }
                    var choices=root.GetProperty("choices");
                    // Azure/New-API/One-API/OpenRouter frequently emit empty choices:[] frames for prompt filters, heartbeats, or final usage.
                    if (choices.GetArrayLength()==0) return null;
                    if (choices.GetArrayLength()!=1 || finish!=null) throw new JsonException();
                    var choice=choices[0];
                    if (choice.TryGetProperty("index",out var index) && index.GetInt32()!=0) throw new JsonException();
                    content=Message(choice.GetProperty("delta"),tools,true,false);
                    if (choice.TryGetProperty("finish_reason",out var reason) && reason.GetString() is { Length: >0 } why)
                        finish=tools.Finish(why);
                }
                else
                {
                    bool done=root.GetProperty("done").GetBoolean();
                    if (root.TryGetProperty("message",out var message)) content=Message(message,tools,true,true);
                    else if (!done) throw new JsonException();
                    if (done)
                    {
                        finish=tools.Finish(LocalFinish(root));
                        stopped=true;
                    }
                }
            }
            else
            {
                string? type=Kind(root);
                if (type=="ping") return null;
                if (!started && type!="message_start" || finish!=null && type!="message_stop") throw new JsonException();
                int index=root.TryGetProperty("index",out var idx) ? idx.GetInt32() : -1;
                switch(type)
                {
                    case "message_start":
                        var message=root.GetProperty("message");
                        if (started || message.GetProperty("role").GetString()!="assistant") throw new JsonException();
                        started=true;
                        model=message.GetProperty("model").GetString() ?? "";
                        return null;
                    case "content_block_start":
                        if (index >= 0 && !contentBlocks.Add(index)) throw new JsonException();
                        var block=root.GetProperty("content_block");
                        if (Kind(block)=="tool_use")
                        {
                            tools.ClaudeStart(index,block,true);
                            return null;
                        }
                        if (Kind(block) is "thinking" or "redacted_thinking") return null;
                        if (Kind(block)!="text" || tools.IsTool(index)) throw new JsonException();
                        content=block.GetProperty("text").GetString() ?? "";
                        if (content.Length==0) return null;
                        break;
                    case "content_block_delta":
                        var delta=root.GetProperty("delta");
                        if (Kind(delta)=="input_json_delta")
                        {
                            tools.ClaudeDelta(index,delta.GetProperty("partial_json").GetString() ?? throw new JsonException());
                            return null;
                        }
                        if (tools.IsTool(index)) throw new JsonException();
                        if (Kind(delta) is "thinking_delta" or "signature_delta") return null;
                        if (Kind(delta)!="text_delta") throw new JsonException();
                        content=delta.GetProperty("text").GetString() ?? throw new JsonException();
                        break;
                    case "content_block_stop":
                        if (index>=0 && !contentBlocks.Remove(index)) throw new JsonException();
                        if (tools.IsTool(index)) tools.ClaudeStop(index);
                        return null;
                    case "message_delta":
                        if (contentBlocks.Count!=0) throw new JsonException();
                        finish=tools.Finish(Finish(root.GetProperty("delta").GetProperty("stop_reason").GetString()),true);
                        return null;
                    case "message_stop":
                        if (finish==null) throw new JsonException();
                        stopped=true;
                        break;
                    default: throw new JsonException();
                }
            }
            return JsonSerializer.Serialize(new {id="compatible",@object="chat.completion.chunk",created=0,model,
                choices=new[]{new {index=0,delta=new {content},finish_reason=finish}}});
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default)
        {
            token.ThrowIfCancellationRequested();
            if (buffer.IsEmpty) return 0;
            while (remainder.IsEmpty)
            {
                if (stopped) return 0;
                var data=new StringBuilder();
                while (true)
                {
                    string? line=await reader.ReadLineAsync(token).ConfigureAwait(false);
                    if (line==null)
                    {
                        if (data.Length!=0) throw new JsonException();
                        // Chatbox openai-chat-sse-termination: synthesize [DONE] if upstream sent valid finish_reason then closed EOF cleanly.
                        if (vendor=="openai" && finish!=null && !stopped)
                        {
                            stopped=true;
                            remainder=Encoding.UTF8.GetBytes("data: [DONE]\n\n");
                            break;
                        }
                        return 0;
                    }
                    if (line.Length==0) break;
                    if (line.AsSpan().TrimStart().StartsWith("{",StringComparison.Ordinal))
                    {
                        if (data.Length!=0 || vendor is not (null or "local")) throw new JsonException();
                        vendor="local";
                        data.Append(line);
                        break;
                    }
                    if (!line.StartsWith("data:",StringComparison.Ordinal)) continue;
                    if (data.Length!=0) data.Append('\n');
                    data.Append(line.AsSpan(5).TrimStart());
                }
                if (data.Length==0 || ConvertEvent(data.ToString()) is not { } payload) continue;
                remainder=Encoding.UTF8.GetBytes("data: "+payload+"\n\n");
            }
            int size=Math.Min(buffer.Length,remainder.Length);
            remainder[..size].CopyTo(buffer);
            remainder=remainder[size..];
            return size;
        }
    }
}
