using System.Text;
using System.Text.Json;
using CheatL.Assistant.AgentTools;

namespace CheatL.Assistant;

// History is explicitly supplied by the caller. Never recover invisible context
// from another session. One exchange is indivisible, even under pressure.
public sealed record ToolExchange(string CallId, string Name, string ArgumentsJson, string ResultCallId, string Result);
public sealed record ConversationTurn(string User, string Assistant, IReadOnlyList<ToolExchange> Exchanges);

public static class AssistantContextBudget
{
    public const int DefaultWindow = 131_072;
    internal const int OutputReserve = 8_192;
    const int Envelope = 128;
    const string Omitted = "[较早的参考内容已省略]";
    static readonly UTF8Encoding Utf8 = new(false,true);

    // One unit per UTF-8 byte is a conservative estimate for byte-based BPEs.
    // No encoding files, remote tokenizer, or model state are required.
    public static int Estimate(string system, string user) =>
        checked(Envelope + Utf8.GetByteCount(system) + Utf8.GetByteCount(user));

    public static AiDraft CreateConversation(string system, string intent, IReadOnlyList<ConversationTurn> history,
        int contextTokens = DefaultWindow)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(system);
        ArgumentException.ThrowIfNullOrWhiteSpace(intent);
        if (history == null || history.Count > 128 || contextTokens is <= 2048 or > 1_048_576)
            throw Invalid();
        if (system.Length > 64_000 || intent.Length > 64_000) throw Invalid();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        foreach (var turn in history)
        {
            if (turn is not { User: not null, Assistant: not null, Exchanges.Count: <= 8 }) throw Invalid();
            total += turn.User.Length + (long)turn.Assistant.Length;
            foreach (var pair in turn.Exchanges)
            {
                if (pair is not { Result: not null } || !ToolResponse.ValidId(pair.CallId)
                    || !ToolResponse.ValidName(pair.Name) || pair.CallId != pair.ResultCallId || !ids.Add(pair.CallId)
                    || !TtcToolDispatcher.ValidArguments(pair.ArgumentsJson)) throw Invalid();
                total += pair.Result.Length + (long)pair.ArgumentsJson.Length;
            }
            if (total > 2_097_152) throw Invalid();
        }

        string latest = "\n[本次用户请求]\n" + intent;
        int reserve = Math.Min(OutputReserve, Math.Max(2048, contextTokens / 4));
        int available = contextTokens - reserve - Estimate(system,latest);
        int chars = AssistantClient.PreviewLimit - new AiDraft(system,latest).Preview.Length;
        if (available < 0 || chars < 0) throw Invalid();
        var kept = new List<string>();
        // Keep the latest turn first. Trim long results to bounded JSON summaries
        // before losing a pair. Never splice a tool result into another turn.
        for (int i=history.Count-1; i>=0; i--)
        {
            var turn = history[i];
            string Render(bool brief) => JsonSerializer.Serialize(new
            {
                user = brief ? Excerpt(turn.User,160) : turn.User,
                assistant = brief ? Excerpt(turn.Assistant,160) : turn.Assistant,
                exchanges = turn.Exchanges.Select(x => new
                {
                    tool_call = new { id=x.CallId, name=x.Name, arguments=x.ArgumentsJson },
                    tool_result = new { id=x.ResultCallId, content=brief ? Summarize(x.Result,384) : x.Result },
                    summarized = brief
                })
            })+"\n";
            string block = Render(false);
            if (block.Length > chars || Utf8.GetByteCount(block)>available) block = Render(true);
            if (block.Length > chars || Utf8.GetByteCount(block)>available)
            {
                if (i==history.Count-1 && turn.Exchanges.Count>0) throw Invalid();
                break;
            }
            kept.Add(block);
            chars -= block.Length;
            available -= Utf8.GetByteCount(block);
        }
        kept.Reverse();
        return new(system,string.Concat(kept)+latest) { ContextTokens=contextTokens,
            PriorCallIds=ids, OmittedTurns=history.Count-kept.Count };
    }

    static ArgumentException Invalid() => new("对话预算不足、历史过长或工具请求与结果不成对。");

    static string Excerpt(string value, int length)
    {
        if (value.Length <= length) return value;
        if (value.Contains("<tool_",StringComparison.OrdinalIgnoreCase)) return Omitted;
        if (char.IsHighSurrogate(value[length-1])) length--;
        return value[..length]+"…";
    }

    // Only structural counts and short status fields survive an overlong tool result.
    // Do not truncate a JSON string or forward arbitrary fragments of a provider response.
    public static string Summarize(string result, int maxBytes = 1024)
    {
        if (maxBytes is < 128 or > 12_000) throw Invalid();
        int bytes = Utf8.GetByteCount(result);
        if (bytes <= maxBytes) return result;
        var summary = new SortedDictionary<string,object>(StringComparer.Ordinal)
        {
            ["truncated"]=true, ["original_bytes"]=bytes
        };
        if (bytes <= 524288)
        {
            try
            {
                using var doc = JsonDocument.Parse(result,new JsonDocumentOptions { MaxDepth=24 });
                if (doc.RootElement.ValueKind == JsonValueKind.Array) summary["count"]=doc.RootElement.GetArrayLength();
                if (doc.RootElement.ValueKind == JsonValueKind.Object && AssistantProtocol.Unique(doc.RootElement))
                    foreach (string key in new[] {"status","ok","count","total","success","error_code"})
                        if (doc.RootElement.TryGetProperty(key,out var v) &&
                            (v.ValueKind is JsonValueKind.True or JsonValueKind.False ||
                             v.ValueKind==JsonValueKind.Number && v.TryGetInt64(out _) ||
                             v.ValueKind==JsonValueKind.String && v.GetString() is { Length: <= 40 } s &&
                             s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')))
                        {
                            summary[key]=v;
                            if (Utf8.GetByteCount(JsonSerializer.Serialize(summary))>maxBytes) summary.Remove(key);
                        }
                return JsonSerializer.Serialize(summary);
            }
            catch (JsonException) { }
        }
        return JsonSerializer.Serialize(summary);
    }

    // This path is used by the desktop preview. User questions and system rules
    // are immutable. References are reduced by whole records, before previewing.
    internal static string FitReferences(string system,string user,string reference)
    {
        int bytes = DefaultWindow - OutputReserve - Estimate(system,user);
        if (bytes < 0) throw Invalid();
        if (Utf8.GetByteCount(reference)<=bytes) return reference;
        bytes -= Utf8.GetByteCount(Omitted);
        if (bytes < 0) throw Invalid();
        if (reference.TrimStart().StartsWith('{') || reference.TrimStart().StartsWith("[{",StringComparison.Ordinal) ||
            reference.Contains("<tool_",StringComparison.OrdinalIgnoreCase) ||
            reference.Contains("\"tool_call",StringComparison.OrdinalIgnoreCase) ||
            reference.Contains("\"tool_result",StringComparison.OrdinalIgnoreCase))
            return Omitted;
        var rows = new List<string>();
        foreach (var line in reference.Split('\n').Reverse())
        {
            int cost = 1+Utf8.GetByteCount(line);
            if (cost > bytes) break;
            rows.Add(line);
            bytes -= cost;
        }
        rows.Add(Omitted);
        rows.Reverse();
        return string.Join("\n",rows);
    }
}
