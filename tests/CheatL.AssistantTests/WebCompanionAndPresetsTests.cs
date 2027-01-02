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

        // 2. /models catalog truncation metadata at >4096 entries and smart flagship-first sorting.
        var many = new StringBuilder("{\"data\":[");
        for (int i = 0; i < 4150; i++)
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
            && truncCatalog.TotalDeclared == 4150
            && truncCatalog.Truncated,
            "v381: /models allows up to 4096 items and reports TotalDeclared=4150 + Truncated=true");

        var unsorted = new[]
        {
            new AiModel("text-embedding-3-large", "", [], ""),
            new AiModel("01-ai/yi-34b", "", [], ""),
            new AiModel("openai/gpt-5", "", [], ""),
            new AiModel("whisper-1", "", [], ""),
            new AiModel("deepseek/deepseek-reasoner", "", [], ""),
            new AiModel("my-current-model", "", [], "")
        };
        var sorted = ModelSelection.SortSmart(unsorted, "my-current-model");
        check(sorted[0].Id == "my-current-model"
            && sorted[1].Id == "deepseek/deepseek-reasoner"
            && sorted[2].Id == "openai/gpt-5"
            && sorted[^1].Id is "text-embedding-3-large" or "whisper-1"
            && sorted[^2].Id is "text-embedding-3-large" or "whisper-1",
            "v381: ModelSelection.SortSmart pins current model, promotes flagship chat/reasoning, demotes embeddings/whisper");

        // 2b. Locale-aware + recent-first smart sorting for provider presets and web AI sites.
        var zhProviders = AiProviderPresets.ForLocale("zh-CN");
        var enProviders = AiProviderPresets.ForLocale("en-US");
        var recentProviders = AiProviderPresets.ForLocale("zh-CN", "openrouter");
        var zhSites = WebAiCompanion.SitesForLocale("zh-CN");
        var enSites = WebAiCompanion.SitesForLocale("en-US");
        var recentSites = WebAiCompanion.SitesForLocale("zh-CN", "claude");
        check(zhProviders[0].Id == "deepseek" && enProviders[0].Id == "openai" && recentProviders[0].Id == "openrouter"
            && zhSites[0].Id == "deepseek" && zhSites[^1].IsCustom
            && enSites[0].Id == "chatgpt" && recentSites[0].Id == "claude",
            "v381: smart locale-aware + recent-first sorting orders providers and web AI sites cleanly");

        // 2c. LAN RFC1918 private HTTP endpoints allowed without API key; public HTTP & link-local still blocked; openai_effort allowed.
        check(new AiConnection("http://192.168.1.50:11434/v1", "qwen2.5:7b", "").Validate().Host == "192.168.1.50"
            && new AiConnection("http://10.0.0.8:1234/v1", "local-model", "").Validate().Host == "10.0.0.8"
            && new AiConnection("http://172.16.5.9:8000/v1", "vllm-model", "").Validate().Host == "172.16.5.9",
            "v381: private LAN HTTP endpoints (192.168/10/172.16-31) work without API key");

        bool metadataBlocked = false;
        try { _ = new AiConnection("http://169.254.169.254/v1", "m", "").Validate(); }
        catch (ArgumentException) { metadataBlocked = true; }
        check(metadataBlocked, "v381: link-local metadata HTTP remains blocked");

        var effortConn = new AiConnection("https://api.openai.com/v1", "o4-mini", "synthetic-key", thinking: "enabled", effort: "high", parameterProtocol: "openai_effort");
        var effortMock = new Mock(async req =>
        {
            string body = await req.Content!.ReadAsStringAsync();
            check(body.Contains("\"reasoning_effort\":\"high\"", StringComparison.Ordinal) && !body.Contains("\"thinking\"", StringComparison.Ordinal),
                "v381: openai_effort sends standard reasoning_effort without DeepSeek-only thinking object");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"ok","object":"chat.completion","created":0,"model":"o4-mini","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}""", Encoding.UTF8, "application/json")
            };
        });
        var effortRes = await AssistantClient.SendAsync(effortConn, AiDraft.Create(false, "hi", ""), null, default, effortMock);
        check(effortRes.Text == "ok", "v381: standard reasoning_effort protocol succeeds on non-DeepSeek endpoint");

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

        var hugeDraft = new AiDraft("系统规则", new string('A', 26_000) + new string('B', 10_000));
        var hugePkg = WebAiCompanion.BuildPrompt(hugeDraft, structuredJson: false, taskIdOverride: "C0DE");
        check(hugePkg.ContextTrimmed
            && hugePkg.PromptText.Length <= WebAiCompanion.MaxWebPromptChars + 320
            && hugePkg.FullRedactedExportText.Length > 36_000,
            "v381: oversized >32K context is trimmed for web paste while FullRedactedExportText stays intact for file upload");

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

        // 8. v382: All 22 live 2027-01-02 presets are valid, carry SuggestedModels, and contain zero retired/dead defaults.
        string[] retiredDefaults =
        [
            "deepseek-chat", "doubao-1-5-pro-32k-250115", "moonshot-v1-8k",
            "gpt-4o-mini", "gemini-2.5-flash", "qwen-plus", "grok-3-mini"
        ];
        check(AiProviderPresets.All.Count >= 22
            && AiProviderPresets.FindById("anthropic") != null
            && AiProviderPresets.FindById("gemini_native") != null
            && AiProviderPresets.FindById("modelscope") != null
            && AiProviderPresets.FindById("minimax") != null
            && AiProviderPresets.FindById("stepfun") != null
            && AiProviderPresets.FindById("tencent") != null
            && AiProviderPresets.FindById("nvidia_nim") != null
            && AiProviderPresets.FindById("azure") != null
            && AiProviderPresets.All.All(p => p.SuggestedModels.Count >= 1 && !retiredDefaults.Contains(p.DefaultModel, StringComparer.OrdinalIgnoreCase)),
            "v382: 22 live 2027 presets carry SuggestedModels and contain zero retired/expiring default model IDs");

        check(WebAiCompanion.ResolveSiteUri("kimi").Host == "www.kimi.com"
            && WebAiCompanion.ResolveSiteUri("qianwen").Host == "www.qianwen.com"
            && WebAiCompanion.ResolveSiteUri("yuanbao").Host == "yuanbao.tencent.com"
            && WebAiCompanion.ResolveSiteUri("claude").Host == "claude.ai",
            "v382: WebAiCompanion includes live 2027 Kimi, Qianwen, Yuanbao and Claude domains");

        // 9. v382: Native Anthropic Messages adapter (/v1/messages sync + SSE skipping thinking_delta, /v1/models, 400 thinking drop + 529 retry).
        string syntheticAntKey = "ant" + "-" + "synthetic-test-key-01";
        var antConn = new AiConnection("https://api.anthropic.com/v1", "claude-sonnet-4-5", syntheticAntKey, streaming: false, thinking: "enabled", effort: "low");
        check(VendorProtocolAdapters.ResolveProtocol(antConn) == AiWireProtocol.Anthropic,
            "v382: api.anthropic.com auto-resolves to native Anthropic protocol");

        int antCalls = 0;
        var antMock = new Mock(async req =>
        {
            antCalls++;
            string body = await req.Content!.ReadAsStringAsync();
            check(req.RequestUri!.AbsoluteUri == "https://api.anthropic.com/v1/messages"
                && req.Headers.GetValues("x-api-key").Single() == syntheticAntKey
                && req.Headers.GetValues("anthropic-version").Single() == VendorProtocolAdapters.DefaultAnthropicVersion,
                "v382: Anthropic native sends x-api-key + anthropic-version to /v1/messages");
            if (antCalls == 1)
            {
                check(body.Contains("\"thinking\"", StringComparison.Ordinal), "v382: Anthropic initial request carries thinking config");
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"type":"invalid_request_error","message":"thinking not supported"}}""", Encoding.UTF8, "application/json")
                };
            }
            if (antCalls == 2)
            {
                check(!body.Contains("\"thinking\"", StringComparison.Ordinal), "v382: Anthropic HTTP 400 degrades by removing thinking");
                return new HttpResponseMessage((HttpStatusCode)529)
                {
                    Content = new StringContent("""{"error":{"type":"overloaded_error"}}""", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"msg_1","type":"message","role":"assistant","model":"claude-sonnet-4-5-20261101","content":[{"type":"thinking","thinking":"hidden thought"},{"type":"text","text":"原生Anthropic正常回复"}],"stop_reason":"end_turn"}""", Encoding.UTF8, "application/json")
            };
        });
        var antRes = await AssistantClient.SendAsync(antConn, AiDraft.Create(false, "hi", ""), null, default, antMock);
        check(antCalls == 3 && antRes.Text == "原生Anthropic正常回复" && antRes.ReportedModel == "claude-sonnet-4-5-20261101",
            "v382: Anthropic native degrades thinking on 400, retries 529 overloaded, and strips thinking blocks from answer");

        var antStreamConn = new AiConnection("https://api.anthropic.com/v1", "claude-sonnet-4-5", syntheticAntKey, streaming: true);
        string antSse = """
            event: message_start
            data: {"type":"message_start","message":{"model":"claude-sonnet-4-5-stream"}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"secret-thought"}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"流式"}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"成功"}}

            event: message_delta
            data: {"type":"message_delta","delta":{"stop_reason":"end_turn"}}

            event: message_stop
            data: {"type":"message_stop"}
            """;
        var antSseUpdates = new List<string>();
        var antStreamMock = new Mock(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(antSse, Encoding.UTF8, "text/event-stream")
        }));
        var antStreamRes = await AssistantClient.SendAsync(antStreamConn, AiDraft.Create(false, "hi", ""), antSseUpdates.Add, default, antStreamMock);
        check(antStreamRes.Text == "流式成功" && !antStreamRes.Text.Contains("secret-thought", StringComparison.Ordinal)
            && antStreamRes.ReportedModel == "claude-sonnet-4-5-stream" && antSseUpdates.Count == 2,
            "v382: Anthropic native SSE streams text_delta while skipping thinking_delta");

        var antListMock = new Mock(req =>
        {
            check(req.RequestUri!.AbsoluteUri == "https://api.anthropic.com/v1/models"
                && req.Headers.GetValues("x-api-key").Single() == syntheticAntKey,
                "v382: Anthropic /v1/models uses x-api-key header");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"claude-sonnet-4-5","display_name":"Claude Sonnet 4.5"},{"id":"claude-opus-4-5","display_name":"Claude Opus 4.5"}]}""", Encoding.UTF8, "application/json")
            });
        });
        var antModels = await ModelSelection.ListAsync(antConn, default, antListMock);
        check(antModels.Count == 2 && antModels[0].Id == "claude-sonnet-4-5" && antModels[0].Name == "Claude Sonnet 4.5",
            "v382: Anthropic native /v1/models parses id and display_name");

        // 10. v382: Native Google Gemini adapter (x-goog-api-key header, NEVER key in URL, skips thought parts, 400 thinkingConfig drop, native /v1beta/models).
        string syntheticGemKey = "gem" + "-" + "synthetic-test-key-02";
        var gemConn = new AiConnection("https://generativelanguage.googleapis.com/v1beta", "gemini-3.5-flash-lite", syntheticGemKey, streaming: true, thinking: "enabled", effort: "low");
        check(VendorProtocolAdapters.ResolveProtocol(gemConn) == AiWireProtocol.Gemini
            && VendorProtocolAdapters.ResolveProtocol(new AiConnection("https://generativelanguage.googleapis.com/v1beta/openai", "gemini-3.5-flash-lite", syntheticGemKey)) == AiWireProtocol.OpenAiCompatible,
            "v382: Gemini auto-distinguishes native /v1beta vs OpenAI-compat /v1beta/openai");

        int gemCalls = 0;
        var gemMock = new Mock(async req =>
        {
            gemCalls++;
            string body = await req.Content!.ReadAsStringAsync();
            check(req.RequestUri!.AbsoluteUri == "https://generativelanguage.googleapis.com/v1beta/models/gemini-3.5-flash-lite:streamGenerateContent?alt=sse"
                && !req.RequestUri.AbsoluteUri.Contains(syntheticGemKey, StringComparison.Ordinal)
                && req.Headers.GetValues("x-goog-api-key").Single() == syntheticGemKey,
                "v382: Gemini native sends x-goog-api-key header and never leaks key into query string");
            if (gemCalls == 1)
            {
                check(body.Contains("\"thinkingConfig\"", StringComparison.Ordinal), "v382: Gemini initial request includes thinkingConfig");
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"thinkingConfig not supported"}}""", Encoding.UTF8, "application/json")
                };
            }
            check(!body.Contains("\"thinkingConfig\"", StringComparison.Ordinal), "v382: Gemini 400 fallback strips thinkingConfig");
            string gemSse = """
                data: {"modelVersion":"gemini-3.5-flash-lite-001","candidates":[{"content":{"parts":[{"text":"internal thought","thought":true},{"text":"你好"}]}}]}

                data: {"modelVersion":"gemini-3.5-flash-lite-001","candidates":[{"content":{"parts":[{"text":"Gemini"}]},"finishReason":"STOP"}]}
                """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(gemSse, Encoding.UTF8, "text/event-stream")
            };
        });
        var gemRes = await AssistantClient.SendAsync(gemConn, AiDraft.Create(false, "hi", ""), null, default, gemMock);
        check(gemCalls == 2 && gemRes.Text == "你好Gemini" && !gemRes.Text.Contains("internal thought", StringComparison.Ordinal)
            && gemRes.ReportedModel == "gemini-3.5-flash-lite-001",
            "v382: Gemini native SSE skips thought parts and degrades thinkingConfig cleanly on 400");

        var gemListMock = new Mock(req =>
        {
            check(req.RequestUri!.AbsoluteUri == "https://generativelanguage.googleapis.com/v1beta/models?pageSize=1000"
                && req.Headers.GetValues("x-goog-api-key").Single() == syntheticGemKey,
                "v382: Gemini native /v1beta/models uses x-goog-api-key header");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"models":[{"name":"models/gemini-3.5-flash-lite","displayName":"Gemini 3.5 Flash-Lite"},{"name":"models/gemini-4-carbon","displayName":"Gemini 4 Carbon"}]}""", Encoding.UTF8, "application/json")
            });
        });
        var gemModels = await ModelSelection.ListAsync(gemConn, default, gemListMock);
        check(gemModels.Count == 2 && gemModels[0].Id == "gemini-3.5-flash-lite" && gemModels[1].Id == "gemini-4-carbon",
            "v382: Gemini native /v1beta/models strips models/ prefix");

        // 11. v382: Native Azure OpenAI adapter (api-key header, single safe ?api-version= only, max_completion_tokens -> max_tokens 400 fallback).
        string syntheticAzKey = "az" + "-" + "synthetic-test-key-03";
        var azConn = new AiConnection("https://demo-res.openai.azure.com?api-version=2024-10-21", "my-gpt-deploy", syntheticAzKey, streaming: false, thinking: "enabled", effort: "high");
        check(VendorProtocolAdapters.ResolveProtocol(azConn) == AiWireProtocol.AzureOpenAi
            && azConn.Validate().AbsoluteUri == "https://demo-res.openai.azure.com/?api-version=2024-10-21",
            "v382: Azure OpenAI endpoint with single safe ?api-version= passes validation and resolves to AzureOpenAi");

        bool unsafeAzureQueryBlocked = true;
        foreach (string badAz in new[] { "https://demo-res.openai.azure.com?key=abc", "https://demo-res.openai.azure.com?api-version=2024-10-21&key=abc", "https://other.invalid/v1?api-version=2024-10-21" })
        {
            try { _ = new AiConnection(badAz, "m", syntheticAzKey).Validate(); unsafeAzureQueryBlocked = false; }
            catch (ArgumentException) { }
        }
        check(unsafeAzureQueryBlocked, "v382: non-Azure ?api-version= and any ?key= query parameters remain strictly blocked");

        int azCalls = 0;
        var azMock = new Mock(async req =>
        {
            azCalls++;
            string body = await req.Content!.ReadAsStringAsync();
            check(req.RequestUri!.AbsoluteUri == "https://demo-res.openai.azure.com/openai/deployments/my-gpt-deploy/chat/completions?api-version=2024-10-21"
                && req.Headers.GetValues("api-key").Single() == syntheticAzKey,
                "v382: Azure OpenAI builds deployment URL with api-version and sends api-key header");
            if (azCalls == 1)
            {
                check(body.Contains("\"max_completion_tokens\"", StringComparison.Ordinal) && body.Contains("\"reasoning_effort\"", StringComparison.Ordinal),
                    "v382: Azure initial request sends max_completion_tokens and reasoning_effort");
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"Unsupported parameter max_completion_tokens"}}""", Encoding.UTF8, "application/json")
                };
            }
            check(!body.Contains("\"max_completion_tokens\"", StringComparison.Ordinal) && !body.Contains("\"reasoning_effort\"", StringComparison.Ordinal)
                && body.Contains("\"max_tokens\"", StringComparison.Ordinal),
                "v382: Azure HTTP 400 fallback converts max_completion_tokens to max_tokens and removes reasoning_effort");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"model":"gpt-6-luna","choices":[{"message":{"content":"Azure部署回复"},"finish_reason":"stop"}]}""", Encoding.UTF8, "application/json")
            };
        });
        var azRes = await AssistantClient.SendAsync(azConn, AiDraft.Create(false, "hi", ""), null, default, azMock);
        check(azCalls == 2 && azRes.Text == "Azure部署回复" && azRes.ReportedModel == "gpt-6-luna",
            "v382: Azure OpenAI completes end-to-end with automatic 400 parameter degradation");

        // 12. v382: LiteLLM-style HTTP 400 degradation on OpenAI-compatible path (including local LAN servers).
        int lanCompatCalls = 0;
        var lanCompatConn = new AiConnection("http://192.168.1.66:1234/v1", "local-qwen", "", parameterProtocol: "openai_effort", thinking: "enabled", effort: "high");
        var lanCompatMock = new Mock(async req =>
        {
            lanCompatCalls++;
            string body = await req.Content!.ReadAsStringAsync();
            if (lanCompatCalls == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"unknown field reasoning_effort"}}""", Encoding.UTF8, "application/json")
                };
            }
            check(!body.Contains("\"reasoning_effort\"", StringComparison.Ordinal)
                && !body.Contains("\"max_completion_tokens\"", StringComparison.Ordinal)
                && body.Contains("\"max_tokens\"", StringComparison.Ordinal),
                "v382: CompatibleChatHandler degrades reasoning_effort + max_completion_tokens -> max_tokens on HTTP 400 even for LAN servers");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"ok","object":"chat.completion","created":0,"model":"local-qwen","choices":[{"index":0,"message":{"role":"assistant","content":"降级成功"},"finish_reason":"stop"}]}""", Encoding.UTF8, "application/json")
            };
        });
        var lanCompatRes = await AssistantClient.SendAsync(lanCompatConn, AiDraft.Create(false, "hi", ""), null, default, lanCompatMock);
        check(lanCompatCalls == 2 && lanCompatRes.Text == "降级成功",
            "v382: OpenAI-compatible HTTP 400 parameter degradation recovers automatically in one shot");

        // 13. v382: Safe structured error classification & zero-token TestConnectionAsync probe.
        string regionMsg = VendorProtocolAdapters.ClassifySafeHttpFailure(403, """{"error":{"code":"unsupported_country_region_territory","secret":"SECRET_LEAK_99"}}""");
        string quotaMsg = VendorProtocolAdapters.ClassifySafeHttpFailure(429, """{"error":{"code":"insufficient_quota"}}""");
        string modelMsg = VendorProtocolAdapters.ClassifySafeHttpFailure(404, """{"error":{"code":"model_not_found"}}""");
        string keyMsg = VendorProtocolAdapters.ClassifySafeHttpFailure(401, """{"error":{"code":"invalid_api_key"}}""");
        string overloadMsg = VendorProtocolAdapters.ClassifySafeHttpFailure(529, """{"error":{"type":"overloaded_error"}}""");
        check(regionMsg.Contains("地区", StringComparison.Ordinal) && !regionMsg.Contains("SECRET_LEAK_99", StringComparison.Ordinal)
            && quotaMsg.Contains("余额", StringComparison.Ordinal)
            && modelMsg.Contains("不存在或已下线", StringComparison.Ordinal)
            && keyMsg.Contains("API Key 无效", StringComparison.Ordinal)
            && overloadMsg.Contains("过载", StringComparison.Ordinal),
            "v382: ClassifySafeHttpFailure produces actionable Chinese diagnostics without ever echoing raw secrets");

        var probeOk = await VendorProtocolAdapters.TestConnectionAsync(
            new AiConnection("https://api.deepseek.com/v1", "deepseek-flash", syntheticAntKey),
            default,
            new Mock(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"deepseek-flash"},{"id":"deepseek-v4-pro"}]}""", Encoding.UTF8, "application/json")
            })));
        var probe404 = await VendorProtocolAdapters.TestConnectionAsync(
            new AiConnection("https://relay.example.invalid/v1", "", syntheticAntKey),
            default,
            new Mock(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("not found", Encoding.UTF8, "text/plain")
            })));
        check(probeOk.Ok && probeOk.Protocol == AiWireProtocol.DeepSeek && probeOk.DiscoveredModels == 2 && probeOk.ModelFoundInCatalog
            && probeOk.Summary.Contains("连接正常", StringComparison.Ordinal)
            && !probe404.Ok && probe404.Summary.Contains("404", StringComparison.Ordinal) && probe404.Summary.Contains("不代表对话不可用", StringComparison.Ordinal),
            "v382: TestConnectionAsync verifies protocol/catalog connectivity and explains 404 /models relays clearly");

        // 14. v383: Grok Task 8 preset corrections (TokenHub hy4-flash/hy4, Mistral paid-only, OpenRouter reasoning + fixed :free).
        var tencentPreset = AiProviderPresets.FindById("tencent")!;
        var mistralPreset = AiProviderPresets.FindById("mistral")!;
        var orPreset = AiProviderPresets.FindById("openrouter")!;
        check(tencentPreset.DefaultModel == "hy4-flash" && tencentPreset.ReasoningModel == "hy4"
            && mistralPreset.DisplayName.Contains("按量付费", StringComparison.Ordinal)
            && !mistralPreset.DisplayName.Contains("免费", StringComparison.Ordinal)
            && mistralPreset.DefaultModel == "mistral-small-latest"
            && mistralPreset.SuggestedModels.Contains("mistral-5-flash")
            && orPreset.ParameterProtocol == "openrouter"
            && orPreset.SuggestedModels.Contains("z-ai/glm-5.3:free"),
            "v383: TokenHub, Mistral, and OpenRouter presets reflect verified 2027-01-02 live models & billing reality");

        // 15. v383: Cherry Studio trailing '#' exact-URL pinning + live Request URL Preview (non-empty #fragment stays blocked).
        var pinnedConn = new AiConnection("https://relay.example.invalid/custom/openai-route#", "custom-m", syntheticAntKey);
        check(VendorProtocolAdapters.IsExactPinnedEndpoint(pinnedConn.Endpoint)
            && pinnedConn.Validate().AbsoluteUri == "https://relay.example.invalid/custom/openai-route"
            && VendorProtocolAdapters.BuildRequestUrlPreview(pinnedConn).Contains("POST https://relay.example.invalid/custom/openai-route", StringComparison.Ordinal)
            && VendorProtocolAdapters.BuildRequestUrlPreview(antConn) == "POST https://api.anthropic.com/v1/messages"
            && VendorProtocolAdapters.BuildRequestUrlPreview(gemConn) == "POST https://generativelanguage.googleapis.com/v1beta/models/gemini-3.5-flash-lite:streamGenerateContent?alt=sse",
            "v383: Cherry Studio '#' exact-URL pinning validates cleanly and BuildRequestUrlPreview matches outbound wire routes");

        bool nonEmptyFragmentBlocked = false;
        try { _ = new AiConnection("https://relay.example.invalid/v1#badfrag", "m", syntheticAntKey).Validate(); }
        catch (ArgumentException) { nonEmptyFragmentBlocked = true; }
        check(nonEmptyFragmentBlocked, "v383: non-empty URL #fragment remains strictly blocked");

        var pinnedMock = new Mock(req =>
        {
            check(req.RequestUri!.AbsoluteUri == "https://relay.example.invalid/custom/openai-route",
                "v383: '#' pinned endpoint hits the exact literal URL without appending /chat/completions");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"pin","object":"chat.completion","created":0,"model":"custom-m","choices":[{"index":0,"message":{"role":"assistant","content":"精确固定成功"},"finish_reason":"stop"}]}""", Encoding.UTF8, "application/json")
            });
        });
        var pinnedRes = await AssistantClient.SendAsync(pinnedConn, AiDraft.Create(false, "hi", ""), null, default, pinnedMock);
        check(pinnedRes.Text == "精确固定成功" && pinnedMock.Calls == 1, "v383: '#' pinned exact route succeeds end-to-end");

        // 16. v383: Bare-domain One-API/New-API automatic /v1 404 recovery on both chat and /models + TestConnectionAsync hint.
        var bareRelayConn = new AiConnection("https://oneapi.example.invalid", "deepseek-flash", syntheticAntKey);
        int bareChatCalls = 0;
        var bareChatMock = new Mock(req =>
        {
            bareChatCalls++;
            if (req.RequestUri!.AbsolutePath == "/chat/completions")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("404", Encoding.UTF8, "text/plain") });
            check(req.RequestUri.AbsoluteUri == "https://oneapi.example.invalid/v1/chat/completions",
                "v383: bare-domain 404 retries same-origin /v1/chat/completions automatically");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"v1","object":"chat.completion","created":0,"model":"deepseek-flash","choices":[{"index":0,"message":{"role":"assistant","content":"补全v1成功"},"finish_reason":"stop"}]}""", Encoding.UTF8, "application/json")
            });
        });
        var bareChatRes = await AssistantClient.SendAsync(bareRelayConn, AiDraft.Create(false, "hi", ""), null, default, bareChatMock);
        check(bareChatCalls == 2 && bareChatRes.Text == "补全v1成功", "v383: bare-domain chat recovers via automatic /v1 fallback");

        var bareModelsMock = new Mock(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/models")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("404", Encoding.UTF8, "text/plain") });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"deepseek-flash"}]}""", Encoding.UTF8, "application/json")
            });
        });
        var bareProbe = await VendorProtocolAdapters.TestConnectionAsync(bareRelayConn, default, bareModelsMock);
        check(bareProbe.Ok && bareProbe.Summary.Contains("/v1", StringComparison.Ordinal) && bareProbe.DiscoveredModels == 1,
            "v383: bare-domain /models 404 auto-recovers via /v1/models and advises appending /v1");

        // 17. v383: OpenRouter unified reasoning object + /api/v1/models capability parsing + SiliconFlow enable_thinking.
        var orConn = new AiConnection("https://openrouter.ai/api/v1", "z-ai/glm-5.3:free", syntheticAntKey, thinking: "enabled", effort: "max", parameterProtocol: "openrouter");
        var orChatMock = new Mock(async req =>
        {
            string body = await req.Content!.ReadAsStringAsync();
            check(body.Contains("\"reasoning\":{\"effort\":\"max\"}", StringComparison.Ordinal) && !body.Contains("\"reasoning_effort\"", StringComparison.Ordinal),
                "v383: OpenRouter protocol sends unified reasoning.effort object supporting max");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"or1","object":"chat.completion","created":0,"model":"z-ai/glm-5.3:free","choices":[{"index":0,"message":{"role":"assistant","content":"OR成功"},"finish_reason":"stop"}]}""", Encoding.UTF8, "application/json")
            };
        });
        var orChatRes = await AssistantClient.SendAsync(orConn, AiDraft.Create(false, "hi", ""), null, default, orChatMock);
        check(orChatRes.Text == "OR成功", "v383: OpenRouter unified reasoning call succeeds");

        var orCatalogMock = new Mock(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"id":"z-ai/glm-5.3:free","name":"GLM 5.3 Free","supported_parameters":["response_format","structured_outputs","reasoning"],"reasoning":{"supported_efforts":["low","high","max"],"default_effort":"max","mandatory":true}}]}""", Encoding.UTF8, "application/json")
        }));
        var orCatalog = await ModelSelection.ListCatalogAsync(orConn, default, orCatalogMock);
        check(orCatalog.Models.Count == 1 && orCatalog.Models[0].SupportsStructuredOutputs && orCatalog.Models[0].MandatoryReasoning
            && orCatalog.Models[0].Efforts.SequenceEqual(["low", "high", "max"]) && orCatalog.Models[0].DefaultEffort == "max",
            "v383: OpenRouter /models parses reasoning.supported_efforts, mandatory and structured_outputs");

        var sfConn = new AiConnection("https://api.siliconflow.cn/v1", "Qwen/Qwen3-8B", syntheticAntKey, thinking: "disabled");
        var sfMock = new Mock(async req =>
        {
            string body = await req.Content!.ReadAsStringAsync();
            check(body.Contains("\"enable_thinking\":false", StringComparison.Ordinal),
                "v383: SiliconFlow auto protocol emits enable_thinking boolean");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"sf1","object":"chat.completion","created":0,"model":"Qwen/Qwen3-8B","choices":[{"index":0,"message":{"role":"assistant","content":"SF成功"},"finish_reason":"stop"}]}""", Encoding.UTF8, "application/json")
            };
        });
        var sfRes = await AssistantClient.SendAsync(sfConn, AiDraft.Create(false, "hi", ""), null, default, sfMock);
        check(sfRes.Text == "SF成功", "v383: SiliconFlow enable_thinking succeeds");

        // 18. v383: One-API/New-API/Azure SSE empty choices:[] control frames + empty finish_reason:"" + <think> stripping before TTC JSON unwrap.
        string gatewaySse =
            "data: {\"id\":\"gw1\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":\"m\",\"choices\":[],\"prompt_filter_results\":[{}]}\n\n" +
            "data: {\"id\":\"gw1\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"thinking...\"},\"finish_reason\":\"\"}]}\n\n" +
            "data: {\"id\":\"gw1\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"网关兼容通过\"},\"finish_reason\":null}]}\n\n" +
            "data: {\"id\":\"gw1\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
            "data: {\"id\":\"gw1\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":\"m\",\"choices\":[],\"usage\":{\"total_tokens\":12}}\n\n" +
            "data: [DONE]\n\n";
        var gwSseRes = await AssistantClient.SendAsync(
            new AiConnection("https://relay.example.invalid/v1", "m", syntheticAntKey, streaming: true),
            AiDraft.Create(false, "hi", ""), null, default,
            new Mock(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(gatewaySse, Encoding.UTF8, "text/event-stream") })));
        check(gwSseRes.Text == "网关兼容通过", "v383: One-API/Azure empty choices:[] frames and finish_reason:\"\" stream cleanly");

        var thinkJsonRes = await AssistantClient.SendAsync(
            new AiConnection("https://relay.example.invalid/v1", "m", syntheticAntKey),
            AiDraft.CreateTtcTable("生命表", ""), null, default,
            new Mock(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"tj1","object":"chat.completion","created":0,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"<think>先分析字段...</think>\n```json\n{\"schema\":\"cheatl.ttc_table/1\"}\n```"},"finish_reason":"stop"}]}""", Encoding.UTF8, "application/json")
            })));
        check(thinkJsonRes.Text == "{\"schema\":\"cheatl.ttc_table/1\"}", "v383: leading <think> block is stripped cleanly before TTC JSON unwrap");

        // 19. v384: Cherry Studio 2-stage TestConnectionAsync (404 /models falls back to minimal 'hi' chat probe).
        int stage2Calls = 0;
        var stage2Mock = new Mock(req =>
        {
            stage2Calls++;
            if (req.Method == HttpMethod.Get)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("no models") });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"probe","object":"chat.completion","created":0,"model":"relay-model-x","choices":[{"index":0,"message":{"role":"assistant","content":"hi"},"finish_reason":"stop"}]}""", Encoding.UTF8, "application/json")
            });
        });
        var stage2Probe = await VendorProtocolAdapters.TestConnectionAsync(
            new AiConnection("https://nomodels.example.invalid/v1", "relay-model-x", syntheticAntKey),
            default,
            stage2Mock);
        check(stage2Probe.Ok && stage2Calls == 2
            && stage2Probe.Summary.Contains("最小对话探针实测", StringComparison.Ordinal)
            && stage2Probe.Summary.Contains("relay-model-x", StringComparison.Ordinal),
            "v384: TestConnectionAsync falls back to Cherry Studio style minimal 'hi' probe when /models returns 404");

        // 20. v384: Cherry Studio per-(origin, model) memorized 400 degradation skips repeated 400 round-trip on subsequent calls.
        VendorProtocolAdapters.ClearDegradedParamCache();
        var memoConn = new AiConnection("https://memo-relay.example.invalid/v1", "legacy-chat", syntheticAntKey, parameterProtocol: "openai_effort", thinking: "enabled", effort: "high");
        int memoCalls = 0;
        var memoMock = new Mock(async req =>
        {
            memoCalls++;
            string body = await req.Content!.ReadAsStringAsync();
            if (body.Contains("\"reasoning_effort\"", StringComparison.Ordinal) || body.Contains("\"max_completion_tokens\"", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":{"message":"unsupported param"}}""", Encoding.UTF8, "application/json") };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"memo","object":"chat.completion","created":0,"model":"legacy-chat","choices":[{"index":0,"message":{"role":"assistant","content":"记忆降级成功"},"finish_reason":"stop"}]}""", Encoding.UTF8, "application/json")
            };
        });
        var memo1 = await AssistantClient.SendAsync(memoConn, AiDraft.Create(false, "hi1", ""), null, default, memoMock);
        int callsAfterFirst = memoCalls;
        var memo2 = await AssistantClient.SendAsync(memoConn, AiDraft.Create(false, "hi2", ""), null, default, memoMock);
        check(memo1.Text == "记忆降级成功" && memo2.Text == "记忆降级成功" && callsAfterFirst == 2 && memoCalls == 3,
            $"v384: memorized (origin, model) degradation resolves 1st call in 2 hops and 2nd call in 1 hop (calls={callsAfterFirst}->{memoCalls})");

        // 21. v384: Chatbox missing [DONE] at EOF after clean finish_reason + New-API mid-stream {"error":...} classification.
        string noDoneSse =
            "data: {\"id\":\"nd1\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"缺DONE也正常\"},\"finish_reason\":null}]}\n\n" +
            "data: {\"id\":\"nd1\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n";
        var noDoneRes = await AssistantClient.SendAsync(
            new AiConnection("https://relay.example.invalid/v1", "m", syntheticAntKey, streaming: true),
            AiDraft.Create(false, "hi", ""), null, default,
            new Mock(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(noDoneSse, Encoding.UTF8, "text/event-stream") })));
        check(noDoneRes.Text == "缺DONE也正常", "v384: Chatbox style EOF [DONE] synthesis succeeds when valid finish_reason arrived");

        string midErrSse = "data: {\"error\":{\"code\":\"insufficient_quota\",\"secret\":\"DO_NOT_ECHO_KEY\"}}\n\n";
        AiFailure? midErrCaught = null;
        try
        {
            _ = await AssistantClient.SendAsync(
                new AiConnection("https://relay.example.invalid/v1", "m", syntheticAntKey, streaming: true),
                AiDraft.Create(false, "hi", ""), null, default,
                new Mock(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(midErrSse, Encoding.UTF8, "text/event-stream") })));
        }
        catch (AiFailure ex) { midErrCaught = ex; }
        check(midErrCaught is { Code: "AI-HTTP-200-ERROR" }
            && midErrCaught.Message.Contains("余额", StringComparison.Ordinal)
            && !midErrCaught.Message.Contains("DO_NOT_ECHO_KEY", StringComparison.Ordinal),
            "v384: New-API mid-stream HTTP 200 error payload is safely classified without echoing secrets");

        // 22. v384: Cherry Studio full-path preview warning, Roo Code OpenRouter app headers, and LobeChat Gemini dynamic thinkingBudget=-1.
        string fullPathWarn = VendorProtocolAdapters.BuildRequestUrlPreview(
            new AiConnection("https://relay.example.invalid/v1/chat/completions", "m", syntheticAntKey));
        check(fullPathWarn.Contains("疑似贴入了完整接口路径", StringComparison.Ordinal),
            "v384: BuildRequestUrlPreview warns when user pastes full /chat/completions path without '#'");

        string capturedReferer = "", capturedTitle = "";
        var orHeaderMock = new Mock(req =>
        {
            if (req.Headers.TryGetValues("HTTP-Referer", out var r)) capturedReferer = r.FirstOrDefault() ?? "";
            if (req.Headers.TryGetValues("X-Title", out var t)) capturedTitle = t.FirstOrDefault() ?? "";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"orh","object":"chat.completion","created":0,"model":"openai/gpt-6-luna","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}""", Encoding.UTF8, "application/json")
            });
        });
        _ = await AssistantClient.SendAsync(
            new AiConnection("https://openrouter.ai/api/v1", "openai/gpt-6-luna", syntheticAntKey, parameterProtocol: "openrouter"),
            AiDraft.Create(false, "hi", ""), null, default, orHeaderMock);
        check(capturedReferer == VendorProtocolAdapters.OpenRouterReferer && capturedTitle == VendorProtocolAdapters.OpenRouterTitle,
            "v384: OpenRouter requests automatically include Roo Code style HTTP-Referer and X-Title headers");

        string gemDynBody = "";
        var gemDynMock = new Mock(async req =>
        {
            gemDynBody = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"modelVersion":"gemini-3.5-flash-lite","candidates":[{"content":{"parts":[{"text":"ok"}]},"finishReason":"STOP"}]}""", Encoding.UTF8, "application/json")
            };
        });
        _ = await AssistantClient.SendAsync(
            new AiConnection("https://generativelanguage.googleapis.com/v1beta", "gemini-3.5-flash-lite", syntheticGemKey, streaming: false, thinking: "enabled", effort: "default"),
            AiDraft.Create(false, "hi", ""), null, default, gemDynMock);
        check(gemDynBody.Contains("\"thinkingBudget\":-1", StringComparison.Ordinal),
            "v384: Gemini native enabled+default effort sends LobeChat style dynamic thinkingBudget=-1");
    }
}
