using System.Net;
using System.Text;
using CheatL.Assistant;

static class WebCompanionAndPresetsTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        // 1. All mainstream OpenAI-compatible provider presets are well-formed and pass validation.
        check(AiProviderPresets.All.Count >= 12
            && AiProviderPresets.FindById("openrouter") != null
            && AiProviderPresets.FindById("dashscope") != null
            && AiProviderPresets.FindById("xai") != null
            && AiProviderPresets.FindById("gemini") != null
            && AiProviderPresets.FindById("lmstudio") != null,
            "v380: mainstream OpenAI-compatible presets include OpenRouter, DashScope, xAI, Gemini-compat and LM Studio");

        bool allPresetsValid = true;
        foreach (var preset in AiProviderPresets.All)
        {
            var conn = AiProviderPresets.CreateConnection(preset);
            var uri = conn.Validate(requireCredential: false);
            if (!uri.IsAbsoluteUri || conn.Model.Length == 0) allPresetsValid = false;
        }
        check(allPresetsValid, "v380: every provider preset passes AiConnection.Validate(requireCredential: false)");

        // 2. /models catalog truncation metadata at >1024 entries.
        var many = new StringBuilder("{\"data\":[");
        for (int i = 0; i < 1100; i++)
        {
            if (i > 0) many.Append(',');
            many.Append("{\"id\":\"vendor/m-").Append(i).Append("\"}");
        }
        many.Append("]}");
        var truncMock = new Mock(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(many.ToString(), Encoding.UTF8, "application/json")
        }));
        var truncCatalog = await ModelSelection.ListCatalogAsync(
            new AiConnection("https://openrouter.ai/api/v1", "", "synthetic-key"),
            default,
            truncMock);
        check(truncCatalog.Models.Count == ModelSelection.MaxCatalogModels
            && truncCatalog.TotalDeclared == 1100
            && truncCatalog.Truncated,
            "v380: /models caps at 1024 items and reports TotalDeclared=1100 + Truncated=true");

        // 3. WebAiCompanion site resolution & HTTPS security boundaries.
        check(WebAiCompanion.ResolveSiteUri("chatgpt").Host == "chatgpt.com"
            && WebAiCompanion.ResolveSiteUri("claude").Host == "claude.ai"
            && WebAiCompanion.ResolveSiteUri("gemini").Host == "gemini.google.com"
            && WebAiCompanion.ResolveSiteUri("grok").Host == "grok.com"
            && WebAiCompanion.ResolveSiteUri("deepseek").Host == "chat.deepseek.com"
            && WebAiCompanion.ResolveSiteUri("custom", "https://chat.example.org/app").AbsoluteUri == "https://chat.example.org/app",
            "v380: WebAiCompanion resolves built-in web AI sites and valid HTTPS custom URL");

        bool unsafeCustomRejected = true;
        foreach (string bad in new[] { "", "http://chat.example.org/", "javascript:alert(1)", "https://127.0.0.1/chat", "https://user:pass@chat.example.org/", "https://chat.example.org/\r\nbad" })
        {
            try
            {
                _ = WebAiCompanion.ResolveSiteUri("custom", bad);
                unsafeCustomRejected = false;
            }
            catch (ArgumentException) { }
        }
        check(unsafeCustomRejected, "v380: WebAiCompanion rejects http, javascript:, loopback, userinfo and CRLF custom URLs");

        // 4. Redaction strips Windows/Unix user paths and API keys before web copy.
        string fakeSkToken = "sk" + "-" + "1234567890abcdef123456";
        var (redacted, count) = WebAiCompanion.RedactForWeb(
            $@"Path C:\Users\Alice\AppData\Local\Game\save.json and /Users/alice/docs key {fakeSkToken} and MY_ACTIVE_KEY_99",
            "MY_ACTIVE_KEY_99");
        check(count >= 4
            && !redacted.Contains("Alice", StringComparison.OrdinalIgnoreCase)
            && !redacted.Contains(fakeSkToken, StringComparison.Ordinal)
            && !redacted.Contains("MY_ACTIVE_KEY_99", StringComparison.Ordinal)
            && redacted.Contains("<用户>", StringComparison.Ordinal)
            && redacted.Contains("[密钥已隐藏]", StringComparison.Ordinal),
            "v380: RedactForWeb strips local usernames, paths and API secrets before copying to web AI");

        // 5. Prompt building attaches TTC-TASK ID and trims oversized context while preserving full export text.
        var smallDraft = AiDraft.CreateTtcTable("生成生命和金币修改表", @"Path C:\Users\Bob\game.exe");
        var smallPkg = WebAiCompanion.BuildPrompt(smallDraft, structuredJson: true, taskIdOverride: "8f3a");
        check(smallPkg.TaskId == "8F3A"
            && !smallPkg.ContextTrimmed
            && smallPkg.PromptText.Contains("TTC-TASK: 8F3A", StringComparison.Ordinal)
            && !smallPkg.PromptText.Contains("Bob", StringComparison.Ordinal),
            "v380: BuildPrompt embeds TTC-TASK ID and redacts context");

        var hugeDraft = new AiDraft("系统规则", new string('A', 12_000) + new string('B', 6_000));
        var hugePkg = WebAiCompanion.BuildPrompt(hugeDraft, structuredJson: false, taskIdOverride: "C0DE");
        check(hugePkg.ContextTrimmed
            && hugePkg.PromptText.Length <= WebAiCompanion.MaxWebPromptChars + 320
            && hugePkg.FullRedactedExportText.Length > 18_000,
            "v380: oversized context is trimmed for web paste while FullRedactedExportText stays intact for file upload");

        // 6. Tolerant reply parser: Priority 1 task-tagged fence > Priority 2 last JSON fence > Priority 3 prose balanced braces > Priority 4 smart quotes.
        string multiFence = """
            先给你一个示例：
            ```json
            {"wrong": true}
            ```
            以下是最终结果：
            TTC-TASK: 8F3A
            ```json
            {"schema":"cheatl.ttc_table/1","pack_name":"Tagged"}
            ```
            """;
        var r1 = WebAiCompanion.ParseReply(multiFence, "8F3A", expectJson: true);
        check(r1.Success && r1.TaskIdMatched && !r1.TaskIdMismatchWarning
            && r1.ExtractedJson != null && r1.ExtractedJson.Contains("\"Tagged\"", StringComparison.Ordinal),
            "v380: ParseReply prefers task-tagged JSON fence over earlier decoy code blocks");

        string smartQuotesReply = """
            <think>让我思考一下...</think>
            好的，这是你要的表：
            ```json
            {“schema”:“cheatl.ttc_table/1”,“pack_name”:“SmartQuotes”}
            ```
            祝玩得开心！
            """;
        var r2 = WebAiCompanion.ParseReply(smartQuotesReply, "8F3A", expectJson: true);
        check(r2.Success && r2.ExtractedJson != null
            && r2.ExtractedJson.Contains("\"SmartQuotes\"", StringComparison.Ordinal)
            && r2.MethodNote.Contains("智能引号", StringComparison.Ordinal),
            "v380: ParseReply strips <think> block and repairs smart quotes in JSON fences");

        string proseOnlyJson = """
            TTC-TASK: BEEF
            这是正文里的结果：{"schema":"cheatl.ttc_table/1","pack_name":"ProseObj"}，请查收。
            """;
        var r3 = WebAiCompanion.ParseReply(proseOnlyJson, "8F3A", expectJson: true);
        check(r3.Success && r3.TaskIdMismatchWarning && r3.DetectedTaskId == "BEEF"
            && r3.ExtractedJson != null && r3.ExtractedJson.Contains("\"ProseObj\"", StringComparison.Ordinal),
            "v380: ParseReply extracts balanced JSON object from prose and warns on task-ID mismatch");

        var rFail = WebAiCompanion.ParseReply("抱歉，我无法生成这个游戏的修改表，请补充字段名。", "8F3A", expectJson: true);
        check(!rFail.Success && rFail.DisplayText.Contains("无法生成", StringComparison.Ordinal) && rFail.ErrorReason.Length > 0,
            "v380: ParseReply never discards raw reply text when JSON extraction fails");

        // 7. AiSettingsStore web companion preference persistence stays isolated from API profiles.
        string prefDir = Path.Combine(Path.GetTempPath(), "CheatL-WebCompanionPref-" + Guid.NewGuid().ToString("N"));
        try
        {
            var prefStore = new AiSettingsStore(Path.Combine(prefDir, "settings.json"));
            prefStore.SaveWebCompanionPreference("grok", "");
            var loaded1 = prefStore.LoadWebCompanionPreference();
            prefStore.SaveWebCompanionPreference("custom", "https://chat.example.org/");
            var loaded2 = prefStore.LoadWebCompanionPreference();
            check(loaded1.SiteId == "grok" && loaded2.SiteId == "custom" && loaded2.CustomUrl == "https://chat.example.org/"
                && prefStore.Profiles().Count == 0,
                "v380: web companion site preference persists cleanly without altering API profiles");
        }
        finally
        {
            if (Directory.Exists(prefDir)) Directory.Delete(prefDir, true);
        }
    }
}
