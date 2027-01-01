using System.Net;
using System.Text;
using System.Text.Json;
using CheatL.Assistant;
using CheatL.Assistant.AgentTools;

static class Track1CapabilitiesTests
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        // E-1: OllamaStructuredSchemas builds strict object schemas for all 5 local endpoints
        {
            var fieldSchema = OllamaStructuredSchemas.BuildFieldAdvisorSchema(2);
            var transSchema = OllamaStructuredSchemas.BuildTranslatorSchema(3);
            var disambigSchema = OllamaStructuredSchemas.BuildCandidateDisambiguationSchema(["C1", "C2"]);
            var troubleSchema = OllamaStructuredSchemas.BuildTroubleshootSchema("Q1", "3b_q10", LocalTroubleshootAdvisor.ValidActions);
            var routeSchema = OllamaStructuredSchemas.BuildGameRouteSchema(LocalGameRouteAdvisor.ValidRoutes);

            bool ok = fieldSchema.GetProperty("type").GetString() == "object"
                && fieldSchema.GetProperty("additionalProperties").GetBoolean() == false
                && fieldSchema.GetProperty("required").GetArrayLength() == 2
                && transSchema.GetProperty("required").GetArrayLength() == 3
                && disambigSchema.GetProperty("properties").GetProperty("decision").GetProperty("enum").GetArrayLength() == 3
                && troubleSchema.GetProperty("properties").GetProperty("question_id").GetProperty("enum")[0].GetString() == "Q1"
                && troubleSchema.GetProperty("required").GetArrayLength() == 8
                && routeSchema.GetProperty("required").GetArrayLength() == 4;
            check(ok, "v201 E-1: OllamaStructuredSchemas produces strict closed JSON Schema objects for all 5 endpoints");
        }

        // E-1 wire test: LocalTroubleshootAdvisor sends format as JSON Schema object (not bare "json" string)
        {
            JsonValueKind capturedFormatKind = JsonValueKind.Undefined;
            using var handler = new Mock(async req =>
            {
                if (req.RequestUri!.AbsolutePath == "/api/ps")
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"models":[{"model":"test-7b","expires_at":"0001-01-01T00:00:00Z"}]}""", Encoding.UTF8, "application/json")
                    };
                string body = await req.Content!.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                capturedFormatKind = doc.RootElement.GetProperty("format").ValueKind;
                string reply = """{"question_id":"Q20","tier":"7b_q28","diagnosis":"代码补丁需要统一还原","confidence":"high","evidence_used":["已命中补丁状态"],"steps":["打开补丁列表","执行全部还原"],"recommended_action":"restore_all_patches","risk_warning":"请先退出战斗场景"}""";
                string envelope = JsonSerializer.Serialize(new { model = "test-7b", done = true, done_reason = "stop", message = new { role = "assistant", content = reply } });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(envelope, Encoding.UTF8, "application/json") };
            });
            using var http = new HttpClient(handler);
            var advisor = new LocalTroubleshootAdvisor();
            var res = await advisor.AdviseAsync("Q20", new TroubleshootLiveContext("unity_il2cpp", "health", 3, false, false, "", 0, 5, 0.1, "exact_scan"), "http://127.0.0.1:11434", "test-7b", http);
            check(capturedFormatKind == JsonValueKind.Object && res.UsedLocalModel && res.RecommendedAction == "restore_all_patches",
                "v201 E-1: LocalTroubleshootAdvisor transmits structured JSON Schema object to Ollama /api/chat");
        }

        // F: AiToolConfirmModes & AiSettingsStore persistence + backward compatibility
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "cheatl-track1-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(tmpDir);
            try
            {
                string cfg = Path.Combine(tmpDir, "ai.json");
                var store = new AiSettingsStore(cfg);
                store.SaveProfile("p1", "AutoProfile", new AiConnection("https://api.example.com/v1", "m1", "", false, false, "default", "default", "auto", AiToolConfirmModes.Auto), false);
                var loaded = store.Load("p1");
                store.SaveProfile("p2", "SessionProfile", new AiConnection("https://api.example.com/v1", "m2", "", false, false, "default", "default", "auto", AiToolConfirmModes.SessionSameTarget), false);
                var loadedSession = store.Load("p2");

                // Legacy v2 JSON without ToolConfirmMode defaults to "ask"
                string legacyV2 = Path.Combine(tmpDir, "legacy-v2.json");
                File.WriteAllText(legacyV2, """{"Version":2,"ActiveId":"old","Profiles":[{"Id":"old","Name":"Old","Endpoint":"https://api.example.com/v1","Model":"m","Streaming":false,"ProtectedKey":null,"WebSearch":false,"Thinking":"default","Effort":"default","ParameterProtocol":"auto"}]}""");
                var oldLoaded = new AiSettingsStore(legacyV2).Load("old");

                check(loaded?.ToolConfirmMode == AiToolConfirmModes.Auto
                    && loadedSession?.ToolConfirmMode == AiToolConfirmModes.SessionSameTarget
                    && oldLoaded?.ToolConfirmMode == AiToolConfirmModes.Ask
                    && AiToolConfirmModes.Normalize("invalid_mode") == AiToolConfirmModes.Ask,
                    "v201 F: AiSettingsStore persists 3-mode ToolConfirmMode and defaults legacy v2 profiles safely to ask");

                // A: LiveLabelSnapshotStore append, read, cap at 120 candidates, tolerate corrupt line
                string labelPath = Path.Combine(tmpDir, "live-labels.jsonl");
                var labelStore = new LiveLabelSnapshotStore(labelPath);
                var manyCandidates = Enumerable.Range(1, 150)
                    .Select(i => new LiveLabelCandidateItem(i, $"field_{i}", $"字段{i}", "Int32", $"{i * 10}", true, 200 - i, "core", "ApplyAndLock", i == 1, "Unverified"))
                    .ToArray();
                bool appended = labelStore.TryAppend(new LiveLabelSnapshotRecord(
                    LiveLabelSnapshotStore.SchemaVersion, DateTime.UtcNow.ToString("O"), "unity_il2cpp", "fp_abc", "player#1",
                    "apply", "field_2", "20", "999", "999", true, 2, true, manyCandidates));
                File.AppendAllText(labelPath, "{corrupt_json_line\n");
                var readBack = labelStore.ReadAll();
                check(appended && readBack.Count == 1 && readBack[0].ChosenField == "field_2" && readBack[0].ChosenRank == 2
                    && readBack[0].ReadBackMatches && readBack[0].Candidates.Count == 120,
                    "v201 A: LiveLabelSnapshotStore round-trips live ranking snapshots, caps at 120 candidates, and skips corrupt lines");
            }
            finally
            {
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        }

        // G: High-level tools ttc_get_ranked_player_fields and ttc_verify_field_effect registered in catalog and guide
        {
            bool hasRanked = TtcToolDispatcher.Catalog.Any(t => t.Name == "ttc_get_ranked_player_fields" && t.RiskLevel == TtcToolRiskLevel.ReadOnly);
            bool hasVerify = TtcToolDispatcher.Catalog.Any(t => t.Name == "ttc_verify_field_effect" && t.RiskLevel == TtcToolRiskLevel.Mutating);
            string guide = TtcToolDispatcher.BuildCompactToolProtocolGuide();
            check(hasRanked && hasVerify && guide.Contains("ttc_get_ranked_player_fields", StringComparison.Ordinal)
                && guide.Contains("ttc_verify_field_effect", StringComparison.Ordinal),
                "v201 G: High-level token-saving tools registered in BuiltInCatalog and compact protocol guide");
        }
    }
}
