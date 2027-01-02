using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CheatL.Assistant;

public sealed record WebAiSite(string Id, string DisplayName, string Url, bool IsCustom = false);

public sealed record WebAiPromptPackage(
    string TaskId,
    string PromptText,
    string FullRedactedExportText,
    bool ContextTrimmed,
    int RedactedCount);

public sealed record WebAiImportResult(
    bool Success,
    string DisplayText,
    string? ExtractedJson,
    bool TaskIdMatched,
    bool TaskIdMismatchWarning,
    string? DetectedTaskId,
    string MethodNote,
    string ErrorReason);

public static partial class WebAiCompanion
{
    public const int MaxWebPromptChars = 32_000;
    public const int MaxClipboardReplyChars = 1_048_576;

    public static IReadOnlyList<WebAiSite> Sites { get; } =
    [
        new("deepseek", "DeepSeek", "https://chat.deepseek.com/"),
        new("doubao", "豆包", "https://www.doubao.com/chat/"),
        new("kimi", "Kimi", "https://www.kimi.com/"),
        new("qianwen", "千问 (原通义)", "https://www.qianwen.com/"),
        new("yuanbao", "腾讯元宝", "https://yuanbao.tencent.com/"),
        new("chatgpt", "ChatGPT", "https://chatgpt.com/"),
        new("claude", "Claude", "https://claude.ai/"),
        new("gemini", "Gemini", "https://gemini.google.com/app"),
        new("grok", "Grok", "https://grok.com/"),
        new("custom", "自定义网页 (HTTPS)", "", IsCustom: true)
    ];

    static readonly string[] ChineseSiteOrder = ["deepseek", "doubao", "kimi", "qianwen", "yuanbao", "chatgpt", "claude", "gemini", "grok", "custom"];
    static readonly string[] GlobalSiteOrder = ["chatgpt", "claude", "gemini", "grok", "deepseek", "kimi", "qianwen", "doubao", "yuanbao", "custom"];

    public static IReadOnlyList<WebAiSite> SitesForLocale(string? localeCode, string? recentSiteId = null)
    {
        string norm = AssistantLanguage.NormalizeCode(localeCode);
        bool zh = norm is "zh-CN" or "zh-TW";
        string[] order = zh ? ChineseSiteOrder : GlobalSiteOrder;
        string recent = (recentSiteId ?? "").Trim();
        return Sites
            .OrderBy(s =>
            {
                if (s.IsCustom) return 1000;
                if (recent.Length > 0 && s.Id.Equals(recent, StringComparison.OrdinalIgnoreCase)) return -1;
                int idx = Array.IndexOf(order, s.Id);
                return idx >= 0 ? idx : 999;
            })
            .ToArray();
    }

    public static WebAiSite FindSite(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            string key = id.Trim();
            var match = Sites.FirstOrDefault(s => s.Id.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match;
        }
        return Sites[0];
    }

    public static Uri ResolveSiteUri(string? siteId, string? customUrl = null)
    {
        var site = FindSite(siteId);
        if (!site.IsCustom)
            return new Uri(site.Url, UriKind.Absolute);

        string candidate = (customUrl ?? "").Trim();
        if (candidate.Length == 0)
            throw new ArgumentException("请先填写自定义 AI 网页的 HTTPS 地址（例如 https://chat.example.com/）。");
        if (!GuideSearch.SafeLink(candidate) || !Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            || uri.UserInfo.Length > 0)
            throw new ArgumentException("自定义 AI 网页地址必须为合法 HTTPS 网址，不含本机回环地址或账号信息。");
        return uri;
    }

    public static string GenerateTaskId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(2));

    public static (string Text, int RedactedCount) RedactForWeb(string? text, string? activeSecret = null)
    {
        if (string.IsNullOrEmpty(text)) return ("", 0);
        string result = text;
        int count = 0;

        if (!string.IsNullOrWhiteSpace(activeSecret))
        {
            string secret = activeSecret.Trim();
            if (secret.Length >= 4 && result.Contains(secret, StringComparison.Ordinal))
            {
                result = result.Replace(secret, "[密钥已隐藏]", StringComparison.Ordinal);
                count++;
            }
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string slashProfile = userProfile.Replace('\\', '/');
            if (result.Contains(userProfile, StringComparison.OrdinalIgnoreCase))
            {
                result = result.Replace(userProfile, "<用户目录>", StringComparison.OrdinalIgnoreCase);
                count++;
            }
            if (result.Contains(slashProfile, StringComparison.OrdinalIgnoreCase))
            {
                result = result.Replace(slashProfile, "<用户目录>", StringComparison.OrdinalIgnoreCase);
                count++;
            }
        }

        result = WindowsUserPathRegex().Replace(result, m =>
        {
            count++;
            return m.Groups[1].Value + "<用户>";
        });

        result = UnixUserPathRegex().Replace(result, m =>
        {
            count++;
            return m.Groups[1].Value + "<user>";
        });

        result = CommonSecretTokenRegex().Replace(result, _ =>
        {
            count++;
            return "[密钥已隐藏]";
        });

        return (result, count);
    }

    public static WebAiPromptPackage BuildPrompt(
        AiDraft draft,
        bool structuredJson,
        string? activeSecret = null,
        string? taskIdOverride = null)
    {
        ArgumentNullException.ThrowIfNull(draft);
        string taskId = string.IsNullOrWhiteSpace(taskIdOverride)
            ? GenerateTaskId()
            : taskIdOverride.Trim().ToUpperInvariant();

        var (sysRedacted, c1) = RedactForWeb(draft.System, activeSecret);
        var (userRedacted, c2) = RedactForWeb(draft.User, activeSecret);
        int totalRedacted = c1 + c2;

        string header = structuredJson
            ? $"[TTC 网页版 AI 伴侣 · 任务编号 TTC-TASK: {taskId}]\n"
              + $"输出约定（重要）：请只在一个 ```json 代码块内给出完整 JSON 结果，并在代码块前一行写明 `TTC-TASK: {taskId}`。严禁编造内存地址。"
            : $"[TTC 网页版 AI 伴侣 · 任务编号 TTC-TASK: {taskId}]\n"
              + $"说明：以下上下文来自 TTC（添添自适应修改器），已对本机路径与密钥做基础脱敏。请直接按下方任务要求作答，并在回复开头标注 `TTC-TASK: {taskId}`。";

        string footer = structuredJson
            ? $"再次提醒：请将最终可导入的完整 JSON 放在带 `TTC-TASK: {taskId}` 标记的单个 ```json 代码块内回复，便于玩家一键导回 TTC。"
            : $"如需给出 `cheatl.ttc_table/1` 修改表，请放在带 `TTC-TASK: {taskId}` 标记的单个 ```json 代码块内回复。";

        string fullBody = $"{header}\n\n[系统规则]\n{sysRedacted}\n\n[本次输入]\n{userRedacted}\n\n{footer}";
        if (fullBody.Length <= MaxWebPromptChars)
            return new WebAiPromptPackage(taskId, fullBody, fullBody, ContextTrimmed: false, RedactedCount: totalRedacted);

        const string trimNoteTemplate = "\n\n[上下文已按网页粘贴上限截断：原始输入共 {0} 字符；如需完整上下文，请使用 TTC 导出为文本文件并在网页端作为附件上传]";
        int overhead = header.Length + sysRedacted.Length + footer.Length + 160;
        int allowedUserChars = Math.Max(1200, MaxWebPromptChars - overhead);
        string trimmedUser = userRedacted.Length > allowedUserChars
            ? userRedacted[..allowedUserChars].TrimEnd() + string.Format(trimNoteTemplate, userRedacted.Length)
            : userRedacted;

        string trimmedPrompt = $"{header}\n\n[系统规则]\n{sysRedacted}\n\n[本次输入]\n{trimmedUser}\n\n{footer}";
        return new WebAiPromptPackage(taskId, trimmedPrompt, fullBody, ContextTrimmed: true, RedactedCount: totalRedacted);
    }

    public static WebAiImportResult ParseReply(string? rawClipboard, string? expectedTaskId, bool expectJson)
    {
        if (string.IsNullOrWhiteSpace(rawClipboard))
            return new(false, "", null, false, false, null, "", "剪贴板为空，请先在网页 AI 中复制回复后再点导入。");

        string cleaned = rawClipboard.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (cleaned.Length > MaxClipboardReplyChars)
            return new(false, cleaned[..Math.Min(cleaned.Length, 4000)], null, false, false, null, "",
                "剪贴板回复过长（超过 1 MiB），请只复制本轮回复内容后再导入。");

        cleaned = StripLeadingThinkBlock(cleaned);
        if (cleaned.Length == 0)
            return new(false, "", null, false, false, null, "", "剪贴板回复只包含空内容，未检测到正文。");

        string expected = (expectedTaskId ?? "").Trim().ToUpperInvariant();
        var detectedIds = TaskIdRegex().Matches(cleaned)
            .Select(m => m.Groups[1].Value.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        bool taskMatched = expected.Length > 0 && detectedIds.Contains(expected, StringComparer.OrdinalIgnoreCase);
        bool taskMismatch = expected.Length > 0 && detectedIds.Length > 0 && !taskMatched;
        string? detectedFirst = detectedIds.Length > 0 ? detectedIds[0] : null;

        bool lookForJson = expectJson
            || cleaned.Contains("cheatl.ttc_table/1", StringComparison.OrdinalIgnoreCase);

        if (lookForJson)
        {
            if (TryExtractJsonObject(cleaned, expected, out string validJson, out string method))
            {
                return new(
                    Success: true,
                    DisplayText: expectJson ? validJson : cleaned,
                    ExtractedJson: validJson,
                    TaskIdMatched: taskMatched,
                    TaskIdMismatchWarning: taskMismatch,
                    DetectedTaskId: detectedFirst,
                    MethodNote: method,
                    ErrorReason: "");
            }

            if (expectJson)
            {
                return new(
                    Success: false,
                    DisplayText: cleaned,
                    ExtractedJson: null,
                    TaskIdMatched: taskMatched,
                    TaskIdMismatchWarning: taskMismatch,
                    DetectedTaskId: detectedFirst,
                    MethodNote: "",
                    ErrorReason: "未从剪贴板回复中提取到有效 JSON 对象；已将原文保留在右侧供核对，可让网页 AI 只输出一个 ```json 代码块后重试。");
            }
        }

        string display = cleaned.Length > 96_000 ? cleaned[..96_000] : cleaned;
        return new(
            Success: true,
            DisplayText: display,
            ExtractedJson: null,
            TaskIdMatched: taskMatched,
            TaskIdMismatchWarning: taskMismatch,
            DetectedTaskId: detectedFirst,
            MethodNote: taskMatched ? "已匹配当前任务编号并导入文本回复" : "已导入网页 AI 文本回复",
            ErrorReason: "");
    }

    static string StripLeadingThinkBlock(string text)
    {
        if (!text.StartsWith("<think>", StringComparison.OrdinalIgnoreCase)) return text;
        int end = text.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        return end >= 0 ? text[(end + 8)..].Trim() : text;
    }

    static bool TryExtractJsonObject(string text, string expectedTaskId, out string validJson, out string method)
    {
        validJson = "";
        method = "";

        var fences = ExtractFencedBlocks(text);

        // Priority 1: fenced block explicitly paired with expected TTC-TASK ID
        if (expectedTaskId.Length > 0 && fences.Count > 0)
        {
            for (int i = fences.Count - 1; i >= 0; i--)
            {
                var fence = fences[i];
                bool taggedInside = fence.Body.Contains(expectedTaskId, StringComparison.OrdinalIgnoreCase)
                    && TaskIdRegex().IsMatch(fence.Body);
                int prefixStart = Math.Max(0, fence.StartIndex - 220);
                string preceding = text[prefixStart..fence.StartIndex];
                bool taggedBefore = TaskIdRegex().Matches(preceding)
                    .Any(m => m.Groups[1].Value.Equals(expectedTaskId, StringComparison.OrdinalIgnoreCase));

                if ((taggedInside || taggedBefore) && TryNormalizeJsonCandidate(fence.Body, out validJson, out bool repaired))
                {
                    method = repaired ? "按任务编号代码块提取（已修复智能引号）" : "按任务编号代码块提取";
                    return true;
                }
            }
        }

        // Priority 2: last JSON-tagged fenced block, then last any fenced block
        if (fences.Count > 0)
        {
            foreach (bool jsonLangOnly in new[] { true, false })
            {
                for (int i = fences.Count - 1; i >= 0; i--)
                {
                    var fence = fences[i];
                    if (jsonLangOnly && !fence.Language.Equals("json", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (TryNormalizeJsonCandidate(fence.Body, out validJson, out bool repaired))
                    {
                        method = repaired ? "按末段代码块提取 JSON（已修复智能引号）" : "按末段代码块提取 JSON";
                        return true;
                    }
                }
            }
        }

        // Priority 3: outermost balanced { ... } spans in prose (preferring cheatl.ttc_table/1, last to first)
        var spans = ExtractBalancedObjectSpans(text);
        foreach (bool requireSchemaHint in new[] { true, false })
        {
            for (int i = spans.Count - 1; i >= 0; i--)
            {
                string span = spans[i];
                if (requireSchemaHint && !span.Contains("cheatl.ttc_table/1", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (TryNormalizeJsonCandidate(span, out validJson, out bool repaired))
                {
                    method = repaired ? "从正文提取 JSON 对象（已修复智能引号）" : "从正文提取 JSON 对象";
                    return true;
                }
            }
        }

        return false;
    }

    readonly record struct FencedBlock(int StartIndex, string Language, string Body);

    static List<FencedBlock> ExtractFencedBlocks(string text)
    {
        var blocks = new List<FencedBlock>();
        int pos = 0;
        while (pos < text.Length)
        {
            int open = text.IndexOf("```", pos, StringComparison.Ordinal);
            if (open < 0) break;
            int headerEnd = text.IndexOf('\n', open + 3);
            if (headerEnd < 0) break;
            string lang = text[(open + 3)..headerEnd].Trim();
            int close = text.IndexOf("```", headerEnd + 1, StringComparison.Ordinal);
            if (close < 0) break;
            string body = text[(headerEnd + 1)..close].Trim();
            blocks.Add(new FencedBlock(open, lang, body));
            pos = close + 3;
        }
        return blocks;
    }

    static List<string> ExtractBalancedObjectSpans(string text)
    {
        var spans = new List<string>();
        int start = -1, depth = 0;
        bool inString = false, escaped = false;

        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (ch == '\\') escaped = true;
                else if (ch is '"' or '”' or '“' or '＂') inString = false;
                continue;
            }

            if (ch is '"' or '“' or '”' or '＂')
            {
                if (depth > 0) inString = true;
            }
            else if (ch == '{')
            {
                if (depth == 0) start = i;
                depth++;
            }
            else if (ch == '}' && depth > 0)
            {
                depth--;
                if (depth == 0 && start >= 0)
                {
                    spans.Add(text[start..(i + 1)]);
                    start = -1;
                }
            }
        }
        return spans;
    }

    static bool TryNormalizeJsonCandidate(string raw, out string validJson, out bool smartQuotesRepaired)
    {
        validJson = "";
        smartQuotesRepaired = false;
        string candidate = StripLeadingTaskComment(raw.Trim());
        if (candidate.Length < 2 || candidate[0] != '{') return false;

        if (IsValidJsonObject(candidate))
        {
            validJson = candidate;
            return true;
        }

        if (candidate.IndexOfAny(['“', '”', '＂']) >= 0)
        {
            string repaired = candidate.Replace('“', '"').Replace('”', '"').Replace('＂', '"');
            if (IsValidJsonObject(repaired))
            {
                validJson = repaired;
                smartQuotesRepaired = true;
                return true;
            }
        }

        return false;
    }

    static string StripLeadingTaskComment(string text)
    {
        int brace = text.IndexOf('{');
        if (brace <= 0) return text;
        string prefix = text[..brace].Trim();
        if (prefix.Length <= 80 && TaskIdRegex().IsMatch(prefix))
            return text[brace..].Trim();
        return text;
    }

    static bool IsValidJsonObject(string candidate)
    {
        try
        {
            using var doc = JsonDocument.Parse(candidate, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 16
            });
            return doc.RootElement.ValueKind == JsonValueKind.Object && AssistantProtocol.Unique(doc.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"TTC-TASK\s*[:：]\s*([0-9A-Fa-f]{4,8})", RegexOptions.IgnoreCase)]
    private static partial Regex TaskIdRegex();

    [GeneratedRegex(@"([A-Za-z]:[\\/]+Users[\\/]+)([^\\/\r\n""'<>|\s]+)", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsUserPathRegex();

    [GeneratedRegex(@"(/(?:home|Users)/)([^/\r\n""'<>|\s]+)", RegexOptions.IgnoreCase)]
    private static partial Regex UnixUserPathRegex();

    [GeneratedRegex(@"\b(?:sk-[A-Za-z0-9_-]{16,}|AIza[0-9A-Za-z_-]{20,}|gsk_[A-Za-z0-9]{20,}|xai-[A-Za-z0-9]{20,})\b")]
    private static partial Regex CommonSecretTokenRegex();
}
