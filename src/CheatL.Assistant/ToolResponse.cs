using System.Text;
using System.Text.Json;
using CheatL.Assistant.AgentTools;

namespace CheatL.Assistant;

// An inert preview, never a dispatch request. Native calls are not converted
// to the legacy executable markup accepted by the desktop's explicit tools UI.
public sealed record ToolPreview(string Id, string Name, string ArgumentsJson)
{
    public override string ToString() => "Tool preview (arguments omitted)";
}

internal sealed class ToolResponse(IReadOnlySet<string>? previous, string credential)
{
    const int MaxCalls = 8, MaxArgumentBytes = 16_384, MaxTotalBytes = 65_536;
    sealed class Pending(string id, string name)
    {
        public readonly string Id = id;
        public readonly string Name = name;
        public readonly StringBuilder Buffer = new();
        public bool Final, ObjectValue;
        public int Bytes, Fragments;
    }
    readonly SortedDictionary<int, Pending> pending = [];
    readonly HashSet<string> ids = new(StringComparer.Ordinal);
    int totalBytes;
    bool complete;
    public bool HasCalls => pending.Count > 0;
    public IReadOnlyList<ToolPreview> Previews { get; private set; } = [];

    internal static bool ValidId(string? value) => value is { Length: >0 and <=128 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':');
    internal static bool ValidName(string? value) => value is { Length: >0 and <=128 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    static JsonException Invalid() => new("无效、不完整或重复的工具回复。");
    bool ContainsKey(string value) => credential.Length > 0 && value.Contains(credential, StringComparison.Ordinal);

    Pending Start(int index, string? id, string? name)
    {
        if (complete || index is <0 or >127 || pending.Count >= MaxCalls ||
            !ValidId(id) || !ValidName(name) || !ids.Add(id!) || previous?.Contains(id!) == true ||
            ContainsKey(id!) || ContainsKey(name!) || pending.ContainsKey(index)) throw Invalid();
        var item = new Pending(id!,name!);
        pending.Add(index,item);
        return item;
    }

    Pending At(int index) => !complete && pending.TryGetValue(index,out var call) && !call.Final ? call : throw Invalid();

    void Append(Pending item,string text,bool whole)
    {
        int bytes = Encoding.UTF8.GetByteCount(text);
        if (item.ObjectValue || whole && item.Buffer.Length != 0 || ++item.Fragments > 1024 ||
            (item.Bytes += bytes) > MaxArgumentBytes || (totalBytes += bytes) > MaxTotalBytes) throw Invalid();
        item.Buffer.Append(text);
        item.ObjectValue = whole;
    }

    public void Observe(JsonElement message, bool streaming, bool local)
    {
        if (message.TryGetProperty("function_call",out var legacy) && legacy.ValueKind != JsonValueKind.Null) throw Invalid();
        if (!message.TryGetProperty("tool_calls",out var calls) || calls.ValueKind == JsonValueKind.Null) return;
        int ordinal=0;
        var seen = new HashSet<int>();
        foreach (var call in calls.EnumerateArray())
        {
            int index=call.TryGetProperty("index",out var n) ? n.GetInt32() : ordinal;
            if (index is <0 or >=MaxCalls || !seen.Add(index) ||
                call.TryGetProperty("type",out var type) && type.GetString() != "function") throw Invalid();
            var function = call.GetProperty("function");
            string? name=function.TryGetProperty("name",out var label) ? label.GetString() : null;
            string? id=call.TryGetProperty("id",out var identifier) ? identifier.GetString() : null;
            if (local && id == null) id = "local-"+index;
            if (!pending.ContainsKey(index)) Start(index,id,name);
            else if (!streaming || id != null || !string.IsNullOrEmpty(name)) throw Invalid();
            var item=At(index);
            if (function.TryGetProperty("arguments",out var args))
            {
                if (args.ValueKind == JsonValueKind.Object) Append(item,args.GetRawText(),true);
                else Append(item,args.GetString() ?? throw Invalid(),false);
            }
            ordinal++;
        }
    }

    public void ClaudeStart(int index, JsonElement block, bool streaming)
    {
        var item=Start(index,block.GetProperty("id").GetString(),block.GetProperty("name").GetString());
        var input=block.GetProperty("input");
        if (input.ValueKind != JsonValueKind.Object) throw Invalid();
        if (!streaming || input.EnumerateObject().Any()) Append(item,input.GetRawText(),true);
        if (!streaming) item.Final=true;
    }
    public void ClaudeDelta(int index, string part) => Append(At(index),part,false);
    public void ClaudeStop(int index)
    {
        var item=At(index);
        if (item.Fragments==0) Append(item,"{}",true);
        item.Final=true;
    }
    public bool IsTool(int index) => pending.ContainsKey(index);

    public string? Finish(string? reason, bool claude=false)
    {
        if (complete) throw Invalid();
        if (!HasCalls)
        {
            if (reason is not (null or "stop" or "length" or "content_filter")) throw Invalid();
            complete = true;
            return reason;
        }
        if (reason is not ("stop" or "tool_calls" or "tool_use") ||
            claude && (reason != "tool_use" || pending.Values.Any(p => !p.Final)) ||
            !claude && !pending.Keys.SequenceEqual(Enumerable.Range(0,pending.Count))) throw Invalid();
        var list = new List<ToolPreview>();
        foreach (var call in pending.Values)
        {
            var json = AssistantProtocol.UnwrapJson(call.Buffer.ToString());
            if (!TtcToolDispatcher.ValidArguments(json) || ContainsKey(json)) throw Invalid();
            using var doc = JsonDocument.Parse(json);
            if (credential.Length>0 && Secret(doc.RootElement)) throw Invalid();
            list.Add(new(call.Id,call.Name,JsonSerializer.Serialize(doc.RootElement)));
        }
        Previews = list.AsReadOnly();
        complete = true;
        return "stop";
    }

    bool Secret(JsonElement item) => item.ValueKind switch
    {
        JsonValueKind.String => ContainsKey(item.GetString()!),
        JsonValueKind.Object => item.EnumerateObject().Any(p => ContainsKey(p.Name) || Secret(p.Value)),
        JsonValueKind.Array => item.EnumerateArray().Any(Secret),
        _ => false
    };
}
