using System.Text;
using System.Text.Json;

namespace CheatL.Assistant;

public static class AssistantLanguage
{
    // Mirror UiLanguageService without depending on WPF or copying arbitrary text into a prompt.
    public static string NormalizeCode(string? raw)
    {
        string tag = raw?.Trim().Replace('_', '-').ToLowerInvariant() ?? "";
        foreach (string region in new[] { "zh-tw", "zh-hk", "zh-hant" })
            if (tag == region || tag.StartsWith(region + "-", StringComparison.Ordinal)) return "zh-TW";
        return tag.Split('-')[0] switch
        {
            "en" or "english" => "en-US", "es" or "español" => "es-ES",
            "ja" or "日本語" => "ja-JP", "ko" or "한국어" => "ko-KR",
            "ru" or "русский" => "ru-RU", "繁體中文" => "zh-TW", _ => "zh-CN"
        };
    }

    public static string Name(string? raw) => NormalizeCode(raw) switch
    {
        "en-US" => "English", "zh-TW" => "繁體中文", "ja-JP" => "日本語",
        "ko-KR" => "한국어", "ru-RU" => "Русский", "es-ES" => "Español", _ => "简体中文"
    };
}

internal static class AssistantProtocol
{
    internal static bool Unique(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array) return value.EnumerateArray().All(Unique);
        if (value.ValueKind != JsonValueKind.Object) return true;
        var names = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().All(p => names.Add(p.Name) && Unique(p.Value));
    }

    // Some compatible servers omit metadata; explicit truncation or a different model is never OK.
    internal static bool Complete(JsonElement root, string model) =>
        root.ValueKind == JsonValueKind.Object && Unique(root)
        && (!root.TryGetProperty("model", out var tag) || tag.ValueKind == JsonValueKind.String && tag.GetString() == model)
        && (!root.TryGetProperty("done", out var done) || done.ValueKind == JsonValueKind.True)
        && (!root.TryGetProperty("done_reason", out var reason) ||
            reason.ValueKind == JsonValueKind.String && reason.GetString() == "stop");

    // Unwrap only one complete data block. Never select a fragment from mixed prose.
    internal static string UnwrapJson(string raw)
    {
        string text=raw.Trim();
        if (!text.StartsWith("```",StringComparison.Ordinal)) return raw;
        int line=text.IndexOf('\n');
        if (line<3 || !text.EndsWith("```",StringComparison.Ordinal) || line>=text.Length-3 ||
            text[3..line].Trim().ToLowerInvariant() is not ("" or "json")) throw Bad();
        string body=text[(line+1)..^3].Trim();
        try
        {
            using var json=JsonDocument.Parse(body);
            if (json.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)
                || !Unique(json.RootElement)) throw Bad();
            return body;
        }
        catch (JsonException) { throw Bad(); }
        static AiFailure Bad() => new("AI-JSON-FENCE","表格需要单个完整的 JSON 数据块。");
    }

    internal static string Redact(string text, string key, bool streaming = false)
    {
        if (key.Length == 0) return text;
        text = text.Replace(key, "[密钥已隐藏]", StringComparison.Ordinal);
        // A secret split across deltas must not be sent to a progress observer.
        if (streaming)
            for (int n = Math.Min(text.Length, key.Length - 1); n > 0; --n)
                if (text.AsSpan().EndsWith(key.AsSpan(0, n), StringComparison.Ordinal)) return text[..^n];
        return text;
    }
}

// Observe complete SSE data lines as the SDK reads. Never buffer the whole response.
internal sealed class StreamTerminator
{
    readonly StringBuilder line = new();
    public bool Done { get; private set; }

    public void Observe(ReadOnlySpan<byte> bytes)
    {
        foreach (byte value in bytes)
        {
            if (value is 10 or 13)
            {
                if (line.Length <= 64 && line.ToString().StartsWith("data:", StringComparison.Ordinal)
                    && line.ToString()[5..].Trim() == "[DONE]") Done = true;
                line.Clear();
            }
            else if (line.Length <= 64) line.Append((char)value);
        }
    }
}
